using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace Anaglyph.XR.PassthroughCamera
{
	/// <summary>A passthrough camera image with what's needed to place it in the world.</summary>
	public struct PassthroughFrame
	{
		public XRCpuImage image;
		public XRCameraIntrinsics intrinsics;

		/// <summary>CLOCK_MONOTONIC nanoseconds, the clock <see cref="HeadPoseHistory"/> keys on.</summary>
		public long timestampNs;

		public LensPosition lensPosition;

		/// <summary>The lens relative to the head, when the source knows its camera; otherwise look it up.</summary>
		public Pose? lensInHead;
	}

	/// <summary>
	/// Picks the passthrough camera source: Meta's or Snapdragon Spaces' camera API where its subsystem
	/// runs, Android's Camera2 on other headsets. False from <see cref="TryAcquire"/> leaves the caller to AR
	/// Foundation's generic image, as on phones.
	/// </summary>
	public static class PassthroughFrames
	{
		private static bool forceCamera2;

		/// <summary>Development builds: Camera2 even where Meta's camera API runs, to test that path on Quest.</summary>
		public static bool ForceCamera2
		{
			get => forceCamera2;
			set
			{
				forceCamera2 = value && Debug.isDebugBuild;
				if (!forceCamera2) Camera2PassthroughCamera.Stop();
			}
		}

		public static bool UsesCamera2(ARCameraManager cameraManager) =>
			Camera2PassthroughCamera.CanRun && (ForceCamera2 ||
			!MetaPassthroughCamera.IsActive(cameraManager) && !SpacesPassthroughCamera.IsActive(cameraManager));

		/// <summary>No generic AR Foundation image either: Camera2 is being tested in its place.</summary>
		public static bool GenericImageAllowed => !ForceCamera2;

		private static string loggedSource;

		private static void LogSourceOnChange(string source, ARCameraManager cameraManager)
		{
			if (source == loggedSource) return;
			loggedSource = source;
			Debug.Log($"[{nameof(PassthroughFrames)}] source {source}, camera subsystem {cameraManager?.subsystem?.GetType().FullName ?? "null"}");
		}

		public static bool TryAcquire(ARCameraManager cameraManager, out PassthroughFrame frame,
			LensPosition preferredLens = LensPosition.Left)
		{
			if (UsesCamera2(cameraManager))
			{
				LogSourceOnChange("Camera2", cameraManager);
				return Camera2PassthroughCamera.TryAcquireFrame(out frame);
			}
			LogSourceOnChange(SpacesPassthroughCamera.IsActive(cameraManager) ? "Spaces" : "Meta", cameraManager);
			if (SpacesPassthroughCamera.IsActive(cameraManager)) return SpacesPassthroughCamera.TryAcquireFrame(cameraManager, out frame);
			return MetaPassthroughCamera.TryAcquireFrame(cameraManager, out frame, preferredLens);
		}
	}
}
