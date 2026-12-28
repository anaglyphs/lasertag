using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;
#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
using UnityEngine;
using UnityEngine.XR.OpenXR.Features.Meta;
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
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
		public static bool TryAcquireFrame(ARCameraManager cameraManager, out PassthroughFrame frame)
		{
			frame = default;

#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
			if (cameraManager == null || cameraManager.subsystem is not MetaOpenXRCameraSubsystem meta)
				return false;

#if UNITY_ANDROID && !UNITY_EDITOR
			if (RestartIfPermissionGrantedSinceLaunch(cameraManager)) return false;
#endif

			MetaOpenXRCameraSubsystem.AvailableCameras available = meta.GetAvailableCameras();

			MetaOpenXRCameraSubsystem.CameraPosition position;

			// The left eye camera is what the mono world-facing image uses, so
			// prefer it to keep behaviour identical across both code paths.
			if ((available & MetaOpenXRCameraSubsystem.AvailableCameras.LeftEye) != 0)
			{
				position = MetaOpenXRCameraSubsystem.CameraPosition.LeftEye;
				frame.lensPosition = LensPosition.Left;
			}
			else if ((available & MetaOpenXRCameraSubsystem.AvailableCameras.RightEye) != 0)
			{
				position = MetaOpenXRCameraSubsystem.CameraPosition.RightEye;
				frame.lensPosition = LensPosition.Right;
			}
			else
			{
				calibration = default;
				return false;
			}

			// The provider checks its new-image flag here. The frame timestamp describes the last acquisition.
			if (!meta.TryAcquireLatestCpuImageForPosition(position, out XRCpuImage.Cinfo cinfo))
				return false;

			frame.image = new XRCpuImage(meta.cpuImageApi, cinfo);
			if (calibration.camera != meta || calibration.lens != frame.lensPosition || calibration.size != cinfo.dimensions)
			{
				using AndroidTrace trace = new("MetaPassthroughCamera.Intrinsics");
				if (!meta.TryGetIntrinsicsForPosition(position, out XRCameraIntrinsics intrinsics) ||
				    intrinsics.focalLength.x <= 0 || intrinsics.focalLength.y <= 0 ||
				    !float.IsFinite(intrinsics.focalLength.sqrMagnitude + intrinsics.principalPoint.sqrMagnitude))
				{
					frame.image.Dispose();
					frame = default;
					return false;
				}
				calibration = (meta, frame.lensPosition, cinfo.dimensions, intrinsics);
			}
			frame.intrinsics = calibration.intrinsics;

			if (meta.TryGetFrameForPosition(position, GetCameraParams(), out XRCameraFrame cameraFrame) &&
			    cameraFrame.TryGetTimestamp(out long timestampNs))
			{
				frame.timestampNs = timestampNs;
			}
			else
			{
				// Cinfo carries the same capture time in seconds; double holds
				// nanosecond precision at XrTime's magnitude.
				frame.timestampNs = (long)(cinfo.timestamp * 1_000_000_000d);
			}

			return true;
#else
			return false;
#endif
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
			calibration = default;
			Debug.Log($"[{nameof(MetaPassthroughCamera)}] camera permission granted after launch: restarting the camera");
			cameraManager.enabled = false;
			cameraManager.enabled = true;
			return true;
		}
#endif

#if META_OPENXR_2_6_OR_NEWER && (!UNITY_IOS && !UNITY_STANDALONE_LINUX || UNITY_EDITOR)
		private static (MetaOpenXRCameraSubsystem camera, LensPosition lens, Vector2Int size, XRCameraIntrinsics intrinsics) calibration;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetCalibration() => calibration = default;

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
