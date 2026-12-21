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

		private Vector3 lastClear;
		private bool hasLastClear;
		private int trackedFrame = -1;

		public Place Where { get; private set; }
		/// <summary>Distance to the nearest wall's surface at the last tracked position; infinite with no walls.</summary>
		public float Clearance { get; private set; } = float.PositiveInfinity;

		/// <summary>
		/// Moves the point to <paramref name="position"/>. Call every frame: a frame missed forgets the path it took.
		/// A clear straight line from <paramref name="seenFrom"/>, when given, also counts as a way there.
		/// </summary>
		public Place Track(Vector3 position, Vector3? seenFrom = null)
		{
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
			bool cameAlong = hasLastClear && !walls.Crosses(lastClear, position);
			bool seen = seenFrom.HasValue && !walls.Crosses(seenFrom.Value, position);
			bool fresh = !hasLastClear && !seenFrom.HasValue;

			if (Clearance <= 0)
			{
				if (!hasLastClear && seenFrom.HasValue)
				{
					lastClear = seenFrom.Value;
					hasLastClear = true;
				}
				return Where = Place.InWall;
			}
			if (cameAlong || seen || fresh) return SetClear(position);

			if (!hasLastClear)
			{
				lastClear = seenFrom.Value;
				hasLastClear = true;
			}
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
			lastClear = position;
			hasLastClear = true;
			return Where = Place.Clear;
		}
	}
}
