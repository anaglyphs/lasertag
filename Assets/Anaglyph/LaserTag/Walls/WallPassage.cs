using Anaglyph.LaserTag.Maps;
using UnityEngine;

namespace Anaglyph.LaserTag.Walls
{
	/// <summary>
	/// Follows a point, such as a head or a muzzle, as if it were solid against the shown map's walls: a point moved
	/// through a wall is <see cref="Place.Through"/> until it comes back the way it went, while one moved around a
	/// wall's end stays clear.
	/// </summary>
	public sealed class WallPassage
	{
		public enum Place : byte { Clear, InWall, Through }

		private static int currentFrameOfReference;
		private int lastFrameOfReference;
		private Vector3 lastClear;
		private Transform trackingSpace;
		private bool hasLastClear;
		private int trackedFrame = -1;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => currentFrameOfReference = 0;

		public static void ForgetAll() => currentFrameOfReference++;

		public Place Where { get; private set; }
		/// <summary>Distance to the nearest wall's surface at the last tracked position; infinite with no walls.</summary>
		public float Clearance { get; private set; } = float.PositiveInfinity;

		/// <summary>
		/// Moves the point to <paramref name="position"/>. Call every frame: a frame missed forgets the path it took.
		/// A clear straight line from <paramref name="seenFrom"/>, when given, also counts as a way there.
		/// </summary>
		public Place Track(Vector3 position, Vector3? seenFrom = null, Transform relativeTo = null)
		{
			if (lastFrameOfReference != currentFrameOfReference || trackingSpace != relativeTo)
			{
				Forget();
				lastFrameOfReference = currentFrameOfReference;
				trackingSpace = relativeTo;
			}
			if (trackedFrame == Time.frameCount) return Where;
			if (trackedFrame != Time.frameCount - 1) hasLastClear = false;
			trackedFrame = Time.frameCount;

			MapWalls walls = SpaceManager.Instance != null ? SpaceManager.Instance.Walls : null;
			if (walls == null)
			{
				Clearance = float.PositiveInfinity;
				return SetClear(position);
			}

			Clearance = walls.Clearance(position);
			bool fresh = !hasLastClear;
			if (fresh && seenFrom.HasValue) SetClear(seenFrom.Value);
			if (Clearance <= 0) return Where = Place.InWall;
			if (!hasLastClear) return SetClear(position);

			// A rig correction moves the previous head sample along with the current one.
			Vector3 previous = trackingSpace ? trackingSpace.TransformPoint(lastClear) : lastClear;
			if (!walls.Crosses(previous, position) ||
			    (!fresh && seenFrom.HasValue && !walls.Crosses(seenFrom.Value, position)))
				return SetClear(position);

			return Where = Place.Through;
		}

		/// <summary>Takes the point's current place as clear, settling a crossing.</summary>
		public void Settle(Vector3 position) => SetClear(position);

		public void Forget()
		{
			hasLastClear = false;
			trackedFrame = -1;
			Where = Place.Clear;
			Clearance = float.PositiveInfinity;
		}

		private Place SetClear(Vector3 position)
		{
			lastClear = trackingSpace ? trackingSpace.InverseTransformPoint(position) : position;
			hasLastClear = true;
			return Where = Place.Clear;
		}
	}
}
