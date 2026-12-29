using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Anaglyph.Netcode;
using Anaglyph.XR;
using Anaglyph.XR.PassthroughCamera;
using Anaglyph.XR.QRCodes;
using Unity.Collections;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace Anaglyph.LaserTag.Operator
{
	/// <summary>
	/// Scans for an operator's QR code and connects to it.
	/// Picks the best available backend per platform:
	/// 1. AR Foundation <see cref="ARMarkerManager"/> when an active <see cref="XRMarkerSubsystem"/> supports QR codes
	///    (e.g. Meta Quest / Android XR via OpenXR Spatial Entities).
	/// 2. iOS built-in Vision framework (<c>VNDetectBarcodesRequest</c>) on <see cref="ARCameraManager"/> frames.
	/// 3. Burst-accelerated <see cref="QRCodeDecoder"/> on <see cref="PassthroughFrames"/> / <see cref="ARCameraManager"/> frames
	///    (Android, Editor, and fallback when no native marker subsystem is active).
	/// </summary>
	public sealed class OperatorQRScanner : MonoBehaviour
	{
		private const float ScanIntervalSeconds = 0.2f;
		private const float ScannerStartupTimeoutSeconds = 5;

		private static OperatorQRScanner instance;

		public static bool IsScanning => instance != null && instance.scanning;
		public static event Action<bool> ScanningChanged = delegate { };
		public static event Action ScannerUnavailable = delegate { };

		private bool scanning;
		private CancellationTokenSource scanCts;

		// AR Foundation backend
		private ARMarkerManager markerManager;
		private bool markerManagerWasEnabled;
		private CancellationTokenRegistration markerLifetime;

		// Camera frame backend
		private ARCameraManager cameraManager;
		private NativeArray<byte> grayscaleBuffer;

#if UNITY_IOS && !UNITY_EDITOR
		[DllImport("__Internal")]
		private static extern int AnaglyphTryDecodeQRCodeGrayscale(
			byte[] grayscale, int width, int height, byte[] outBuffer, int outBufferCapacity);
		private readonly byte[] iosDecodeBuffer = new byte[512];
		private byte[] managedGrayBuffer;
#endif

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			instance = null;
			ScanningChanged = delegate { };
			ScannerUnavailable = delegate { };
		}

		public static void StartScanning(OperatorQRScanner prefab)
		{
			if (instance == null)
			{
				instance = Instantiate(prefab);
				DontDestroyOnLoad(instance.gameObject);
			}
			instance.BeginScan();
		}

		public static void StopScanning()
		{
			if (instance != null)
				instance.EndScan();
		}

		private void Start()
		{
			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			OnNetcodeStateChanged(NetcodeManagement.State);
		}

		private void OnEnable()
		{
			if (didStart) NetcodeManagement.StateChanged += OnNetcodeStateChanged;
		}

		private void OnDisable()
		{
			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			EndScan();
		}

		private void OnDestroy()
		{
			EndScan();
			if (grayscaleBuffer.IsCreated)
				grayscaleBuffer.Dispose();
			if (instance == this)
				instance = null;
		}

		private void OnNetcodeStateChanged(NetcodeState state)
		{
			if (scanning && state != NetcodeState.Disconnected)
				EndScan();
		}

		private void BeginScan()
		{
			if (scanning)
				return;

			if (NetcodeManagement.State != NetcodeState.Disconnected)
				return;

			scanning = true;
			scanCts = new CancellationTokenSource();
			ScanningChanged.Invoke(true);
			RunScanAsync(scanCts.Token).RunUntilCancelled();
		}

		private void EndScan()
		{
			if (!scanning)
				return;

			scanning = false;
			scanCts?.Cancel();
			scanCts?.Dispose();
			scanCts = null;

			StopARMarkerBackend();
			ScanningChanged.Invoke(false);
		}

		private async Awaitable RunScanAsync(CancellationToken token)
		{
			try
			{
				// 1. Prefer AR Foundation ARMarkerManager when the active XR provider implements XRMarkerSubsystem for QR codes.
				if (TryStartARMarkerBackend())
				{
					// AR Foundation can finish starting the marker provider asynchronously.
					float deadline = Time.unscaledTime + ScannerStartupTimeoutSeconds;
					while (!token.IsCancellationRequested && markerManager != null && markerManager.isActiveAndEnabled)
					{
						if (markerManager.subsystem.running) return;
						if (Time.unscaledTime >= deadline) break;
						await Awaitable.WaitForSecondsAsync(ScanIntervalSeconds, token);
					}
					if (token.IsCancellationRequested) return;
					StopARMarkerBackend();
				}

				// 2. iOS Vision framework or 3. Burst-accelerated camera-frame QR decoder.
				Debug.Log($"[{nameof(OperatorQRScanner)}] Using camera-frame QR scanning backend.");
				await RunCameraFrameLoopAsync(token);
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				Debug.LogException(exception);
				if (!token.IsCancellationRequested) ReportScannerUnavailable();
			}
		}

		private void ReportScannerUnavailable()
		{
			EndScan();
			ScannerUnavailable.Invoke();
		}

		#region AR Foundation ARMarkerManager Backend

		private bool TryStartARMarkerBackend()
		{
			List<XRMarkerSubsystemDescriptor> descriptors = new();
			SubsystemManager.GetSubsystemDescriptors(descriptors);
			if (descriptors.Count == 0)
				return false;

			if (MainXRRig.Instance == null) return false;
			markerManager = MainXRRig.Instance.GetComponent<ARMarkerManager>();
			if (markerManager == null) return false;
			markerManagerWasEnabled = markerManager.enabled;
			markerManager.enabled = true;

			XRMarkerSubsystem subsystem = markerManager.subsystem;
			if (subsystem == null || !SupportsQRCode(subsystem))
			{
				StopARMarkerBackend();
				return false;
			}

			markerLifetime = markerManager.destroyCancellationToken.Register(EndScan);
			markerManager.trackablesChanged.AddListener(OnMarkersChanged);

			// Check any already-tracked QR codes immediately.
			foreach (ARMarker marker in markerManager.trackables)
			{
				if (TryHandleARMarker(marker))
					return true;
			}

			return true;
		}

		private static bool SupportsQRCode(XRMarkerSubsystem subsystem)
		{
			var supported = subsystem.subsystemDescriptor.supportedMarkerTypes;
			if (supported.status.IsError())
				return false;

			foreach (XRMarkerType type in supported.value)
			{
				if (type == XRMarkerType.QRCode)
					return true;
			}
			return false;
		}

		private void OnMarkersChanged(ARTrackablesChangedEventArgs<ARMarker> args)
		{
			if (!scanning) return;

			foreach (ARMarker marker in args.added)
				if (TryHandleARMarker(marker)) return;

			foreach (ARMarker marker in args.updated)
				if (TryHandleARMarker(marker)) return;
		}

		private bool TryHandleARMarker(ARMarker marker)
		{
			if (marker == null || marker.markerType != XRMarkerType.QRCode)
				return false;

			Result<string> result = marker.TryGetStringData();
			if (result.status.IsError() || string.IsNullOrEmpty(result.value))
				return false;

			return TryConnectFromPayload(result.value);
		}

		private void StopARMarkerBackend()
		{
			markerLifetime.Dispose();
			markerLifetime = default;
			if (markerManager == null)
				return;

			markerManager.trackablesChanged.RemoveListener(OnMarkersChanged);

			if (!markerManagerWasEnabled) markerManager.enabled = false;
			markerManager = null;
			markerManagerWasEnabled = false;
		}

		#endregion

		#region Camera Frame Backend (iOS Vision / Burst Fallback)

		private async Awaitable RunCameraFrameLoopAsync(CancellationToken token)
		{
			float lastFrameTime = Time.unscaledTime;
			while (!token.IsCancellationRequested)
			{
				if (cameraManager == null)
					cameraManager = FindAnyObjectByType<ARCameraManager>();

				if (cameraManager != null && TryAcquireGrayscaleFrame(cameraManager, out int width, out int height))
				{
					lastFrameTime = Time.unscaledTime;
					if (TryDecodeGrayscaleFrame(width, height, out string payload) &&
					    TryConnectFromPayload(payload))
					{
						return;
					}
				}
				else if (Time.unscaledTime - lastFrameTime >= ScannerStartupTimeoutSeconds)
				{
					ReportScannerUnavailable();
					return;
				}

				await Awaitable.WaitForSecondsAsync(ScanIntervalSeconds, token);
			}
		}

		private bool TryAcquireGrayscaleFrame(ARCameraManager manager, out int width, out int height)
		{
			width = 0;
			height = 0;

			XRCpuImage image;
			bool acquired = false;

			if (PassthroughFrames.TryAcquire(manager, out PassthroughFrame passthrough))
			{
				image = passthrough.image;
				acquired = true;
			}
			else if (PassthroughFrames.GenericImageAllowed && manager.TryAcquireLatestCpuImage(out image))
			{
				acquired = true;
			}
			else
			{
				return false;
			}

			if (!acquired || !image.valid)
				return false;

			using (image)
			{
				width = image.width;
				height = image.height;
				int pixelCount = width * height;
				EnsureGrayscaleBuffer(pixelCount);

				if (image.format is XRCpuImage.Format.AndroidYuv420_888
				    or XRCpuImage.Format.IosYpCbCr420_8BiPlanarFullRange
				    or XRCpuImage.Format.OneComponent8)
				{
					// Plane 0 is the Y (luma) plane — copy tightly packed rows directly.
					XRCpuImage.Plane yPlane = image.GetPlane(0);
					CopyPlaneTightlyPacked(yPlane, width, height, grayscaleBuffer);
					return true;
				}

				if (image.SupportsGrayscaleConversion())
				{
					bool mirrorY = Application.isEditor;
					image.ConvertToGrayscale(grayscaleBuffer, mirrorY);
					return true;
				}

				return false;
			}
		}

		private bool TryDecodeGrayscaleFrame(int width, int height, out string payload)
		{
			payload = null;

#if UNITY_IOS && !UNITY_EDITOR
			int length = width * height;
			if (managedGrayBuffer == null || managedGrayBuffer.Length < length)
				managedGrayBuffer = new byte[length];

			NativeArray<byte>.Copy(grayscaleBuffer, managedGrayBuffer, length);

			int decodedLen = AnaglyphTryDecodeQRCodeGrayscale(
				managedGrayBuffer, width, height, iosDecodeBuffer, iosDecodeBuffer.Length);
			if (decodedLen > 0)
			{
				payload = Encoding.UTF8.GetString(iosDecodeBuffer, 0, decodedLen);
				return true;
			}
			return false;
#else
			return QRCodeDecoder.TryDecode(grayscaleBuffer, width, height, out payload);
#endif
		}

		private void EnsureGrayscaleBuffer(int length)
		{
			if (grayscaleBuffer.IsCreated && grayscaleBuffer.Length >= length)
				return;

			if (grayscaleBuffer.IsCreated)
				grayscaleBuffer.Dispose();

			grayscaleBuffer = new NativeArray<byte>(length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
		}

		private static void CopyPlaneTightlyPacked(XRCpuImage.Plane plane, int width, int height, NativeArray<byte> dest)
		{
			NativeArray<byte> src = plane.data;
			int rowStride = plane.rowStride;
			int pixelStride = plane.pixelStride;

			if (pixelStride == 1 && rowStride == width)
			{
				NativeArray<byte>.Copy(src, dest, width * height);
				return;
			}

			if (pixelStride == 1)
			{
				for (int y = 0; y < height; y++)
					NativeArray<byte>.Copy(src, y * rowStride, dest, y * width, width);
				return;
			}

			for (int y = 0; y < height; y++)
			{
				int srcRow = y * rowStride;
				int dstRow = y * width;
				for (int x = 0; x < width; x++)
					dest[dstRow + x] = src[srcRow + x * pixelStride];
			}
		}

		#endregion

		private bool TryConnectFromPayload(string payload)
		{
			if (!NetcodeManagement.CanStart || !OperatorQRCode.TryParse(payload, out OperatorQRCode.Target target))
				return false;

			Debug.Log($"[{nameof(OperatorQRScanner)}] Scanned operator QR code ({target.kind}): {target.address}");
			if (target.kind == OperatorQRCode.ConnectionKind.Relay)
				NetcodeManagement.ConnectUnityServices(target.address);
			else
				NetcodeManagement.ConnectLAN(target.address);

			EndScan();
			return true;
		}
	}
}
