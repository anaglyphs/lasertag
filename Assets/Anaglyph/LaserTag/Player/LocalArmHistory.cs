using Anaglyph.XR.Input;
using Anaglyph.XR.VisualLocalization;
using UnityEngine;
using UnityEngine.XR;
using Occluder = Anaglyph.XR.VisualLocalization.PersonSegmenter.Occluder;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>Projects tracked local grips and the ends of extended forearms at the camera exposure.</summary>
	internal sealed class LocalArmHistory
	{
		private struct Sample
		{
			public long time;
			public Vector3? left, right;
		}

		private readonly Sample[] history = new Sample[24];
		private int count;

		public void Clear() => count = 0;

		public void Record(long time)
		{
			history[count++ % history.Length] = new Sample
			{
				time = time, left = Grip(Handedness.Left), right = Grip(Handedness.Right)
			};
		}

		private static Vector3? Grip(Handedness side)
		{
			HandInput hand = HandInput.Get(side);
			if (!hand || !hand.isActiveAndEnabled || HandInput.FollowedCamera ||
			    (hand.TrackingState & InputTrackingState.Position) == 0) return null;
			Vector3 position = hand.Position;
			return float.IsFinite(position.sqrMagnitude) ? position : null;
		}

		public void Project(long exposure, Transform inputSpace, Pose head, Pose camera, PinholeCamera lens,
			out Occluder left, out Occluder right)
		{
			left = right = default;
			for (int i = 2; i <= Mathf.Min(count, history.Length); i++)
			{
				Sample before = history[(count - i) % history.Length];
				if (exposure < before.time) continue;
				Sample after = history[(count - i + 1) % history.Length];
				long span = after.time - before.time;
				if (span <= 0 || span > 50_000_000 || exposure > after.time) return;

				float t = (float)(exposure - before.time) / span;
				Vector3 horizontal = Vector3.ProjectOnPlane(head.right, Vector3.up).normalized;
				Vector3 shoulders = head.position + Vector3.down * 0.25f + Vector3.Cross(Vector3.up, horizontal) * 0.1f;
				Quaternion inverse = Quaternion.Inverse(camera.rotation);
				left = ProjectGrip(before.left, after.left, t, inputSpace, shoulders - horizontal * 0.18f, inverse, camera.position, lens);
				right = ProjectGrip(before.right, after.right, t, inputSpace, shoulders + horizontal * 0.18f, inverse, camera.position, lens);
				return;
			}
		}

		private static Occluder ProjectGrip(Vector3? before, Vector3? after, float t, Transform inputSpace,
			Vector3 shoulder, Quaternion inverse, Vector3 origin, PinholeCamera lens)
		{
			if (!before.HasValue || !after.HasValue || (before.Value - after.Value).sqrMagnitude > 0.2f * 0.2f)
				return default;
			Vector3 grip = Vector3.Lerp(before.Value, after.Value, t);
			if (inputSpace) grip = inputSpace.TransformPoint(grip);
			Vector3 reach = grip - shoulder;
			float length = reach.magnitude;
			Vector3 hand = inverse * (grip - origin);
			if (length > 1.1f || hand.z < 0.2f) return default;

			// A bent elbow can be far from the shoulder-to-grip line. Only extend the grip when reaching.
			Vector3 arm = length > 0.5f ? hand - inverse * (reach * (0.18f / length)) : hand;
			if (arm.z < 0.15f) arm = hand;
			Occluder region = default;
			if (!lens.Project(hand, out region.start) || !lens.Project(arm, out region.end)) return default;
			region.radius = 0.08f * Mathf.Min(lens.fx, lens.fy) / Mathf.Max(hand.z, arm.z);
			return region;
		}
	}
}
