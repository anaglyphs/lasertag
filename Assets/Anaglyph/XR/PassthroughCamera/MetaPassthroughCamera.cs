using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;
#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
using UnityEngine;
using UnityEngine.XR.OpenXR.Features.Meta;
#endif
#if META_OPENXR_2_6_OR_NEWER && UNITY_ANDROID && !UNITY_EDITOR
using Unity.XR.CompositionLayers.Services;
using UnityEngine.Android;
#endif

namespace Anaglyph.XR.PassthroughCamera
{
	/// <summary>
	/// Per-eye passthrough camera access, added in com.unity.xr.meta-openxr 2.6.
	/// The generic AR Foundation camera API only hands out one "world facing"
	/// image without saying which lens produced it; this lets us name the lens,
	/// so its extrinsics can be looked up instead of guessed at.
	/// Everything here no-ops when the package is older than 2.6.
	/// </summary>
	public static class MetaPassthroughCamera
	{
		public static bool IsSupported =>
#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
			true;
#else
			false;
#endif

		/// <summary>Meta's camera subsystem runs, so its per-eye API is the source to use.</summary>
		public static bool IsActive(ARCameraManager cameraManager) =>
#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
			cameraManager != null && cameraManager.subsystem is MetaOpenXRCameraSubsystem;
#else
			false;
#endif

		/// <summary>
		/// Acquires a CPU image from a known physical camera, along with that
		/// camera's own intrinsics and frame timestamp.
		/// </summary>
		/// <returns>False if the per-eye API isn't available, in which case the
		/// caller should fall back to <see cref="ARCameraManager"/>.</returns>
		public static bool TryAcquireFrame(ARCameraManager cameraManager, out PassthroughFrame frame,
			LensPosition preferredLens = LensPosition.Left)
		{
			frame = default;

#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
			if (cameraManager == null || cameraManager.subsystem is not MetaOpenXRCameraSubsystem meta)
				return false;

#if UNITY_ANDROID && !UNITY_EDITOR
			if (RestartIfPermissionGrantedSinceLaunch(cameraManager)) return false;
#endif

			frame.lensPosition = SelectLens(meta.GetAvailableCameras(), preferredLens);
			if (frame.lensPosition == LensPosition.Unknown)
			{
				ResetCalibration();
				return false;
			}

			// Stay on the chosen lens between exposures, even when the other lens has a newer frame.
			bool useRight = frame.lensPosition == LensPosition.Right;
			MetaOpenXRCameraSubsystem.CameraPosition position = useRight
				? MetaOpenXRCameraSubsystem.CameraPosition.RightEye
				: MetaOpenXRCameraSubsystem.CameraPosition.LeftEye;
			// The provider checks its new-image flag here. The frame timestamp describes the last acquisition.
			if (!meta.TryAcquireLatestCpuImageForPosition(position, out XRCpuImage.Cinfo cinfo))
				return false;

			frame.image = new XRCpuImage(meta.cpuImageApi, cinfo);
			if (!TryGetCalibration(meta, position, cinfo.dimensions, out frame.intrinsics))
			{
				frame.image.Dispose();
				frame = default;
				return false;
			}

			frame.timestampNs = FrameTime(meta, position);
			if (frame.timestampNs == 0) frame.timestampNs = (long)(cinfo.timestamp * 1_000_000_000d);

			return true;
#else
			return false;
#endif
		}

		public struct GpuFrame
		{
			public XRTextureDescriptor texture;
			public XRCameraIntrinsics intrinsics;
			public long timestampNs;
		}

		/// <summary>Owns one synchronized pair from beginCameraRendering until endCameraRendering.</summary>
		public sealed class StereoGpuPair
		{
#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
			private MetaOpenXRCameraSubsystem owner;
			private MetaOpenXRCameraSubsystem.XRTextureDescriptorPair pair;
#endif

			public bool TryAcquire(ARCameraManager manager, out GpuFrame left, out GpuFrame right)
			{
				left = right = default;
#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
				if (owner != null || manager.subsystem is not MetaOpenXRCameraSubsystem meta || !meta.running ||
				    SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Vulkan) return false;
#if UNITY_ANDROID && !UNITY_EDITOR
				if (RestartIfPermissionGrantedSinceLaunch(manager)) return false;
#endif
				if (!meta.SupportsStereoImageCapture() || !meta.TryAcquireLatestStereoGpuImagePair(out pair))
					return false;

				owner = meta;
				if (TryRead(pair.leftEyeDescriptor, MetaOpenXRCameraSubsystem.CameraPosition.LeftEye, out left) &&
				    TryRead(pair.rightEyeDescriptor, MetaOpenXRCameraSubsystem.CameraPosition.RightEye, out right))
					return true;

				Release();
				left = right = default;
#endif
				return false;
			}

#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
			private bool TryRead(XRTextureDescriptor texture, MetaOpenXRCameraSubsystem.CameraPosition position,
				out GpuFrame frame)
			{
				frame = default;
				if (!texture.valid || !TryGetCalibration(owner, position, new Vector2Int(texture.width, texture.height),
					    out frame.intrinsics)) return false;
				frame.texture = texture;
				frame.timestampNs = FrameTime(owner, position);
				return true;
			}
#endif

			public void Release()
			{
#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
				if (owner == null) return;
				if (owner.running) owner.ReleaseStereoGpuImagePair(pair);
				owner = null;
				pair = default;
#endif
			}
		}

#if META_OPENXR_2_6_OR_NEWER && UNITY_ANDROID && !UNITY_EDITOR
		private const string HeadsetCameraPermission = "horizonos.permission.HEADSET_CAMERA";
		private const float PermissionCheckIntervalSeconds = 1;

		private static bool awaitingPermission;
		private static float nextPermissionCheckTime;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ReadPermissionAtLaunch()
		{
			awaitingPermission = !Permission.HasUserAuthorizedPermission(HeadsetCameraPermission);
			nextPermissionCheckTime = 0;
		}

		/// <summary>
		/// Meta's camera subsystem reads the camera permission only when it starts: one started
		/// before the grant hands out no images until it is restarted.
		/// </summary>
		private static bool RestartIfPermissionGrantedSinceLaunch(ARCameraManager cameraManager)
		{
			if (!awaitingPermission || Time.unscaledTime < nextPermissionCheckTime) return false;
			nextPermissionCheckTime = Time.unscaledTime + PermissionCheckIntervalSeconds;
			if (!Permission.HasUserAuthorizedPermission(HeadsetCameraPermission)) return false;

			awaitingPermission = false;
			ResetCalibration();
			Debug.Log($"[{nameof(MetaPassthroughCamera)}] camera permission granted after launch: restarting the camera");
			cameraManager.enabled = false;
			cameraManager.enabled = true;

			// OpenXR clears the scene's blend flags when removing passthrough, then applies queued layer changes.
			CompositionLayerManager layerManager = CompositionLayerManager.Instance;
			layerManager.CompositionLayerStateChanged(layerManager.DefaultSceneCompositionLayer);
			return true;
		}
#endif

#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
		private struct Calibration
		{
			public MetaOpenXRCameraSubsystem camera;
			public Vector2Int size;
			public XRCameraIntrinsics intrinsics;
		}

		private static Calibration leftCalibration, rightCalibration;

		private static long FrameTime(MetaOpenXRCameraSubsystem meta, MetaOpenXRCameraSubsystem.CameraPosition position) =>
			meta.TryGetFrameForPosition(position, GetCameraParams(), out XRCameraFrame frame) &&
			frame.TryGetTimestamp(out long time) ? time : 0;

		private static bool TryGetCalibration(MetaOpenXRCameraSubsystem meta,
			MetaOpenXRCameraSubsystem.CameraPosition position, Vector2Int size, out XRCameraIntrinsics intrinsics)
		{
			bool right = position == MetaOpenXRCameraSubsystem.CameraPosition.RightEye;
			ref Calibration calibration = ref (right ? ref rightCalibration : ref leftCalibration);
			if (calibration.camera != meta || calibration.size != size)
			{
				using AndroidTrace trace = new("MetaPassthroughCamera.Intrinsics");
				if (!meta.TryGetIntrinsicsForPosition(position, out intrinsics) ||
				    intrinsics.focalLength.x <= 0 || intrinsics.focalLength.y <= 0 ||
				    !float.IsFinite(intrinsics.focalLength.sqrMagnitude + intrinsics.principalPoint.sqrMagnitude))
					return false;
				calibration = new Calibration { camera = meta, size = size, intrinsics = intrinsics };
			}
			intrinsics = calibration.intrinsics;
			return true;
		}

		private static LensPosition SelectLens(MetaOpenXRCameraSubsystem.AvailableCameras available, LensPosition preference)
		{
			bool left = (available & MetaOpenXRCameraSubsystem.AvailableCameras.LeftEye) != 0;
			bool right = (available & MetaOpenXRCameraSubsystem.AvailableCameras.RightEye) != 0;
			if (right && (!left || preference == LensPosition.Right)) return LensPosition.Right;
			return left ? LensPosition.Left : LensPosition.Unknown;
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetCalibration()
		{
			leftCalibration = default;
			rightCalibration = default;
		}

		private static XRCameraParams GetCameraParams()
		{
			Camera camera = MainXRRig.Camera;

			return new XRCameraParams
			{
				zNear = camera == null ? 0.1f : camera.nearClipPlane,
				zFar = camera == null ? 1000f : camera.farClipPlane,
				screenWidth = Screen.width,
				screenHeight = Screen.height,
				screenOrientation = Screen.orientation,
			};
		}
#endif
	}
}
