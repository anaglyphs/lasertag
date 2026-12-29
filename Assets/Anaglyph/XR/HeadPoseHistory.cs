// ReSharper disable once RedundantUsingDirective
using System.Runtime.InteropServices;
using UnityEngine;

namespace Anaglyph.XR
{
	/// <summary>
	/// Looks up the head pose at a past timestamp. Prefers asking the OpenXR
	/// runtime directly (see <see cref="HeadPoseAtTimeFeature"/>, which is what
	/// OVRPlugin.GetNodePoseStateAtTime does under the hood); when that isn't
	/// available or the runtime has aged the time out, falls back to sampling
	/// densely in onBeforeRender and interpolating between the two samples
	/// bracketing the requested time.
	///
	/// The fallback is approximate and biased: the camera transform holds the
	/// pose the runtime predicted for the frame's display time, but the sample
	/// is stamped with the time it was read, so every sample describes a moment
	/// one prediction interval later than its own timestamp. Looking up a camera
	/// frame therefore returns a head pose that is too new by that interval,
	/// which puts tag poses ahead of where the image saw them and makes them
	/// swim with head motion. Keep the OpenXR feature enabled.
	///
	/// Poses are stored relative to <see cref="MainXRRig.TrackingSpace"/> (the
	/// same space OVR head poses were expressed in), so they stay valid across
	/// rig realignment (e.g. drift correction's AlignSpace).
	///
	/// Timestamps are CLOCK_MONOTONIC nanoseconds. On Quest that is also XrTime, the domain of
	/// ARCameraFrameEventArgs.timestampNs / AROcclusionFrameEventArgs timestamps, so those pass
	/// straight in; Camera2 frames arrive converted to it. <see cref="HeadPoseAtTimeFeature"/>
	/// converts to the runtime's own XrTime when it asks for a pose.
	///
	/// On phones, <see cref="HandheldCameraPoses"/> feeds every camera frame's own pose
	/// and timestamp instead (<see cref="SamplesAreCameraFrames"/>).
	/// </summary>
	[DefaultExecutionOrder(-998)] // after MainXRRig (-999) sets its Instance
	public class HeadPoseHistory : MonoBehaviour
	{
		public static HeadPoseHistory Instance { get; private set; }

		private struct Sample
		{
			public long tNs;
			public Vector3 pos;
			public Quaternion rot;
			public float path;
		}

		// 256 samples ≈ 2.8s of history at 90Hz, ~2.1s at 120Hz.
		private readonly Sample[] ring = new Sample[256];
		private int count;
		private bool trackingReady = true;
		private bool awaitingSample;
		private long validFrom = long.MinValue;
		public bool TrackingReady => trackingReady && AppFocus.IsFocused;
		public event System.Action HistoryCleared = delegate { };

		public void SetTrackingReady(bool ready)
		{
			trackingReady = ready;
			ClearHistory();
		}

		private void OnApplicationFocus(bool focused)
		{
			if (AppFocus.IsLoss(focused)) ClearHistory();
		}

		private void ClearHistory()
		{
			count = 0;
			LastCameraFrameTime = double.NegativeInfinity;
			awaitingSample = true;
			HistoryCleared();
		}

		/// <summary>A head moving further than this in one frame, meters, was a recenter or a teleport, not a walk.</summary>
		[System.NonSerialized] public float JumpThreshold = 0.5f;

		/// <summary>
		/// Head travel so far, meters, in the tracking space (which only drift distorts): the
		/// odometer drift is reckoned in, so anything stamped with it can tell how far the
		/// head has walked since.
		/// </summary>
		public float Path { get; private set; }

		/// <summary>
		/// Samples come from <see cref="AddCameraFrameSample"/>: each is the camera lens itself at one
		/// of its frames, stamped on the camera's clock, rather than the head sampled before rendering.
		/// </summary>
		public bool SamplesAreCameraFrames { get; private set; }
		public double LastCameraFrameTime { get; private set; } = double.NegativeInfinity;

		// how far past the newest camera frame a lookup may land and still get it: image timestamps
		// round-trip through seconds
		private const long CameraFrameToleranceNs = 1_000_000;

		private void Awake() => Instance = this;
		private void OnEnable() => Application.onBeforeRender += Capture;
		private void OnDisable() => Application.onBeforeRender -= Capture;
		private void OnDestroy() { if (Instance == this) Instance = null; }

		private void Capture()
		{
			if (!TrackingReady || MainXRRig.Instance == null || SamplesAreCameraFrames) return;

			Transform ts = MainXRRig.TrackingSpace;
			Transform cam = MainXRRig.Camera.transform;

			// camera pose expressed in tracking space
			Matrix4x4 local = ts.worldToLocalMatrix * cam.localToWorldMatrix;
			Append(MonotonicNs(), local.GetPosition(), local.rotation);
		}

		/// <summary>
		/// A camera frame's lens pose in the XR camera's parent space (where AR Foundation places the
		/// camera), at the frame's timestamp. From the first one on, these are the only samples.
		/// </summary>
		public void AddCameraFrameSample(long timestampNs, Pose inCameraParent)
		{
			if (!TrackingReady || MainXRRig.Instance == null) return;
			if (!SamplesAreCameraFrames)
			{
				SamplesAreCameraFrames = true;
				count = 0;
			}

			if (count > 0 && timestampNs <= ring[(count - 1) % ring.Length].tNs) return;

			LastCameraFrameTime = Time.realtimeSinceStartupAsDouble;
			Matrix4x4 parentToLocal = CameraParentToTrackingSpace();
			Append(timestampNs, parentToLocal.MultiplyPoint(inCameraParent.position), parentToLocal.rotation * inCameraParent.rotation);
		}

		private void Append(long timestampNs, Vector3 position, Quaternion rotation)
		{
			if (awaitingSample)
			{
				validFrom = timestampNs;
				awaitingSample = false;
			}
			if (count > 0)
			{
				float step = Vector3.Distance(position, ring[(count - 1) % ring.Length].pos);
				if (step < JumpThreshold) Path += step;
			}

			ring[count++ % ring.Length] = new Sample { tNs = timestampNs, pos = position, rot = rotation, path = Path };
		}

		public bool TryGetPath(long timestampNs, out float path)
		{
			path = default;
			if (!TryGetBracket(timestampNs, out Sample a, out Sample b)) return false;
			float t = a.tNs == b.tNs ? 0f : (float)((double)(timestampNs - a.tNs) / (b.tNs - a.tNs));
			path = Mathf.Lerp(a.path, b.path, t);
			return true;
		}

		private static Matrix4x4 CameraParentToTrackingSpace()
		{
			Transform parent = MainXRRig.Camera.transform.parent;
			Transform trackingSpace = MainXRRig.TrackingSpace;
			return parent == null || parent == trackingSpace
				? Matrix4x4.identity
				: trackingSpace.worldToLocalMatrix * parent.localToWorldMatrix;
		}

		/// <summary>
		/// Head pose in tracking-space-local coordinates at the given OpenXR
		/// timestamp (e.g. ARCameraFrameEventArgs.timestampNs). Asks the runtime
		/// for the pose at that exact time, and interpolates our own samples
		/// when it won't answer. Returns false if neither source can.
		/// </summary>
		public bool TryGetLocalPose(long timestampNs, out Pose pose)
		{
			pose = default;
			if (!TrackingReady || awaitingSample || timestampNs < validFrom) return false;
			if (SamplesAreCameraFrames) return TryInterpolatePose(timestampNs, out pose);

			bool located = TryLocatePose(timestampNs, out pose);

			if (located && loggedSourceComparison)
				return true;

			bool interpolated = TryInterpolatePose(timestampNs, out Pose interpolatedPose);

			if (located)
			{
				if (interpolated)
					LogSourceComparison(pose, interpolatedPose);

				return true;
			}

			pose = interpolatedPose;
			return interpolated;
		}

		/// <summary>
		/// Asks the OpenXR runtime for the pose at exactly this timestamp. More
		/// accurate than interpolating: our samples are stamped with the time we
		/// read them, but the transform they read holds a pose the runtime
		/// predicted for display time, so they lead reality by about a frame.
		/// </summary>
		private bool TryLocatePose(long timestampNs, out Pose pose)
		{
			pose = default;

			HeadPoseAtTimeFeature feature = HeadPoseAtTimeFeature.Instance;

			if (feature == null)
			{
				if (!loggedMissingFeature)
				{
					loggedMissingFeature = true;
					Debug.LogWarning("HeadPoseHistory: falling back to interpolated samples, " +
					                 "which lead reality by the runtime's prediction interval. " +
					                 "Enable the \"Head Pose At Time\" OpenXR feature under " +
					                 "Project Settings > XR Plug-in Management > OpenXR.");
				}

				return false;
			}

			if (MainXRRig.Instance == null || !feature.TryLocateViewPose(timestampNs, out Pose sessionPose))
				return false;

			// The runtime answers in OpenXR app space, which is the space the XR
			// camera's local transform lives in, so the camera's parent is what
			// maps it into the world. Going through that keeps us correct even
			// when a camera offset sits between the rig and the camera.
			Matrix4x4 originToLocal = CameraParentToTrackingSpace();
			pose = new Pose(
				originToLocal.MultiplyPoint(sessionPose.position),
				originToLocal.rotation * sessionPose.rotation);

			return true;
		}

		private bool TryInterpolatePose(long timestampNs, out Pose pose)
		{
			pose = default;
			if (!TryGetBracket(timestampNs, out Sample a, out Sample b))
				return false;

			float f = (b.tNs == a.tNs) ? 0f
				: (float)((double)(timestampNs - a.tNs) / (b.tNs - a.tNs));
			pose = new Pose(
				Vector3.Lerp(a.pos, b.pos, f),
				Quaternion.Slerp(a.rot, b.rot, f));
			return true;
		}

		private bool loggedMissingFeature;
		private bool loggedSourceComparison;

		// Logged once, to check on device that both sources agree on a space --
		// a large delta means the app space isn't lining up with the rig.
		private void LogSourceComparison(Pose located, Pose interpolated)
		{
			loggedSourceComparison = true;

			Debug.Log("HeadPoseHistory: using xrLocateSpace. " +
			          $"located {located.position}, interpolated {interpolated.position}, " +
			          $"delta {Vector3.Distance(located.position, interpolated.position) * 1000f:F1}mm " +
			          $"{Quaternion.Angle(located.rotation, interpolated.rotation):F2}deg");
		}

		/// <summary>
		/// Estimates head velocity around the given timestamp by finite-differencing
		/// the two bracketing samples. <paramref name="linear"/> is in m/s,
		/// <paramref name="angular"/> is in rad/s (axis * angular speed). Both are in
		/// tracking space, matching OVRPlugin's head Velocity / AngularVelocity.
		/// Returns false if the timestamp is outside the buffered window.
		/// </summary>
		public bool TryGetVelocity(long timestampNs, out Vector3 linear, out Vector3 angular)
		{
			linear = default;
			angular = default;
			if (!TryGetBracket(timestampNs, out Sample a, out Sample b))
				return false;

			float dt = (float)((b.tNs - a.tNs) * 1e-9);
			if (dt <= 0f) return false;

			linear = (b.pos - a.pos) / dt;

			// rotation delta a -> b, taken as the shortest arc
			Quaternion dq = b.rot * Quaternion.Inverse(a.rot);
			if (dq.w < 0f) dq = new Quaternion(-dq.x, -dq.y, -dq.z, -dq.w);
			dq.ToAngleAxis(out float angleDeg, out Vector3 axis);
			if (float.IsInfinity(axis.x) || axis.sqrMagnitude < 1e-9f)
				angular = Vector3.zero;
			else
				angular = axis.normalized * (angleDeg * Mathf.Deg2Rad / dt);

			return true;
		}

		// Finds the two samples (older `a`, newer `b`) whose timestamps bracket the
		// requested time. Walks newest -> oldest.
		private bool TryGetBracket(long timestampNs, out Sample a, out Sample b)
		{
			a = default;
			b = default;
			int n = Mathf.Min(count, ring.Length);
			if (n < 2) return false;

			Sample newest = ring[(count - 1) % ring.Length];
			if (SamplesAreCameraFrames && timestampNs > newest.tNs && timestampNs - newest.tNs <= CameraFrameToleranceNs)
			{
				a = b = newest;
				return true;
			}

			for (int i = 0; i < n - 1; i++)
			{
				Sample newer = ring[(count - 1 - i) % ring.Length];
				Sample older = ring[(count - 2 - i) % ring.Length];

				if (older.tNs <= timestampNs && timestampNs <= newer.tNs)
				{
					a = older;
					b = newer;
					return true;
				}
			}

			return false;
		}

		/// <summary>
		/// The timestamp of the sample a frame before the one taken at <paramref name="timestampNs"/>.
		/// The sample is found by nearness, not order: a timestamp from float Time.time can land a
		/// few microseconds either side of the double-precision stamp of its own frame's sample.
		/// </summary>
		public bool TryGetPreviousSampleTime(long timestampNs, out long previousNs)
		{
			previousNs = 0;
			int n = Mathf.Min(count, ring.Length);
			int nearest = -1;
			long nearestGap = long.MaxValue;
			for (int i = 0; i < n; i++)
			{
				long gap = System.Math.Abs(ring[(count - 1 - i) % ring.Length].tNs - timestampNs);
				if (gap >= nearestGap) continue;
				nearestGap = gap;
				nearest = i;
			}

			if (nearest < 0 || nearest + 1 >= n) return false;
			previousNs = ring[(count - 2 - nearest) % ring.Length].tNs;
			return true;
		}

		/// <summary>The newest sample's timestamp; 0 before any.</summary>
		public long NewestTimestampNs => count > 0 ? ring[(count - 1) % ring.Length].tNs : 0;

		/// <summary>Same as <see cref="TryGetLocalPose"/> but in world space.</summary>
		public bool TryGetWorldPose(long timestampNs, out Pose worldPose)
		{
			worldPose = default;
			if (!TryGetLocalPose(timestampNs, out Pose local)) return false;

			Transform ts = MainXRRig.TrackingSpace;
			worldPose = new Pose(
				ts.TransformPoint(local.position),
				ts.rotation * local.rotation);
			return true;
		}

#if UNITY_ANDROID && !UNITY_EDITOR
		// On Quest, OpenXR XrTime == CLOCK_MONOTONIC, so reading it directly puts
		// our samples in the exact same domain as AR frame timestamps.
		[DllImport("c", EntryPoint = "clock_gettime")]
		private static extern int clock_gettime(int clkId, out Timespec tp);

		[StructLayout(LayoutKind.Sequential)]
		private struct Timespec
		{
			public long tvSec;  // time_t (8 bytes on arm64)
			public long tvNsec; // long  (8 bytes on arm64)
		}

		private const int CLOCK_MONOTONIC = 1;

		public static long MonotonicNs()
		{
			clock_gettime(CLOCK_MONOTONIC, out Timespec ts);
			return ts.tvSec * 1_000_000_000L + ts.tvNsec;
		}
#else
		// Editor / non-Android fallback: the simulator's frames are stamped on this clock
		public static long MonotonicNs() =>
			(long)(Time.timeAsDouble * 1e9);
#endif
	}
}
