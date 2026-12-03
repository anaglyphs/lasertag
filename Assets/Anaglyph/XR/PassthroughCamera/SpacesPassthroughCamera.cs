// The Spaces runtime assembly exists only on Android and in the editor
#if SNAPDRAGON_SPACES && (UNITY_ANDROID || UNITY_EDITOR)
#define SPACES_RUNTIME_AVAILABLE
#endif
using UnityEngine.XR.ARFoundation;
#if SPACES_RUNTIME_AVAILABLE
using System;
using Qualcomm.Snapdragon.Spaces;
using UnityEngine;
using UnityEngine.InputSystem;
#endif

namespace Anaglyph.XR.PassthroughCamera
{
	/// <summary>
	/// Snapdragon Spaces camera frame access: AR Foundation's image, with the lens placed by the
	/// camera pose Spaces reports for each frame. Spaces publishes that pose, in OpenXR app space,
	/// only through its camera input device.
	/// </summary>
	public static class SpacesPassthroughCamera
	{
		public static bool IsActive(ARCameraManager cameraManager) =>
#if SPACES_RUNTIME_AVAILABLE
			cameraManager != null && cameraManager.subsystem is CameraSubsystem;
#else
			false;
#endif

#if SPACES_RUNTIME_AVAILABLE
		private static string lastLoggedFailure;
		private static float nextPoseLog;

		private static bool Fail(string reason)
		{
			if (reason == lastLoggedFailure) return false;
			lastLoggedFailure = reason;
			Debug.LogWarning($"[{nameof(SpacesPassthroughCamera)}] no frame: {reason}");
			return false;
		}
#endif

		public static bool TryAcquireFrame(ARCameraManager cameraManager, out PassthroughFrame frame)
		{
			frame = default;
#if SPACES_RUNTIME_AVAILABLE
			if (!IsActive(cameraManager)) return Fail($"camera subsystem is {cameraManager?.subsystem?.GetType().FullName ?? "null"}");
			if (HeadPoseAtTimeFeature.Instance == null) return Fail("HeadPoseAtTimeFeature not running");

			CameraAccessInputDevice cameraPoseDevice = InputSystem.GetDevice<CameraAccessInputDevice>();
			if (cameraPoseDevice == null) return Fail("no CameraAccessInputDevice");

			Quaternion lensRotationInAppSpace = cameraPoseDevice.ColorCameraRotation.ReadValue();
			if (Quaternion.Dot(lensRotationInAppSpace, lensRotationInAppSpace) < 0.5f) return Fail("camera pose device has no rotation yet");
			Vector3 lensPositionInAppSpace = cameraPoseDevice.ColorCameraPosition.ReadValue();

			if (!cameraManager.TryGetIntrinsics(out frame.intrinsics)) return Fail("no intrinsics");
			if (!cameraManager.TryAcquireLatestCpuImage(out frame.image)) return Fail("no CPU image");

			frame.timestampNs = (long)Math.Round(frame.image.timestamp * 1e9);
			if (!HeadPoseAtTimeFeature.Instance.TryLocateViewPose(frame.timestampNs, out Pose headInAppSpace))
			{
				frame.image.Dispose();
				frame.image = default;
				return Fail($"no head pose at frame time {frame.timestampNs}");
			}

			if (Debug.isDebugBuild && Time.unscaledTime >= nextPoseLog)
			{
				nextPoseLog = Time.unscaledTime + 2;
				Transform liveHead = Camera.main != null ? Camera.main.transform : null;
				Debug.Log($"[{nameof(SpacesPassthroughCamera)}] frame t={frame.timestampNs} now={HeadPoseHistory.MonotonicNs()} " +
				          $"head at frame {headInAppSpace.position:F3} live head {(liveHead ? liveHead.localPosition.ToString("F3") : "none")} " +
				          $"lens in app {lensPositionInAppSpace:F3}");
			}

			Quaternion headInverse = Quaternion.Inverse(headInAppSpace.rotation);
			frame.lensInHead = new Pose(
				headInverse * (lensPositionInAppSpace - headInAppSpace.position),
				headInverse * lensRotationInAppSpace);
			frame.lensPosition = LensPosition.Unknown;
			lastLoggedFailure = null;
			return true;
#else
			return false;
#endif
		}
	}
}
