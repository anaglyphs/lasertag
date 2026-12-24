using Anaglyph.LaserTag.Maps;
using UnityEngine;
using UnityEngine.AI;

namespace Anaglyph.LaserTag.Walls
{
	/// <summary>Which part of the map's walls a collider stands for: a node, or the wall between two.</summary>
	public class WallPiece : MonoBehaviour
	{
		public const string SolidLayerName = "MapWall";

		private NavMeshObstacle obstacle;

		public int Node { get; internal set; }
		public int From { get; internal set; }
		public int To { get; internal set; }

		public bool IsNode => Node != 0;

		public void FitObstacle(Vector3 from, Vector3 to, float height)
		{
			// The collider mesh is in world space. Only the navigation box rotates with the segment.
			if (!obstacle)
			{
				GameObject box = new("Wall Obstacle");
				box.transform.SetParent(transform, false);
				obstacle = box.AddComponent<NavMeshObstacle>();
				obstacle.shape = NavMeshObstacleShape.Box;
				obstacle.center = Vector3.zero;
				obstacle.carving = true;
				obstacle.carveOnlyStationary = false;
				obstacle.carvingMoveThreshold = 0.01f;
			}

			Vector3 along = Vector3.ProjectOnPlane(to - from, Vector3.up);
			obstacle.enabled = along.sqrMagnitude > 1e-8f;
			if (!obstacle.enabled) return;

			Vector3 center = (from + to + Vector3.up * height) * 0.5f;
			obstacle.transform.SetPositionAndRotation(center, Quaternion.LookRotation(along));
			// Allow for floor sampling error and different elevations at the two ends.
			obstacle.size = new Vector3(MapWalls.Thickness + 0.08f, height + Mathf.Abs(to.y - from.y) + 0.2f,
				along.magnitude + 0.08f);
		}

		public static bool TryGet(Collider collider, out WallPiece piece)
		{
			piece = null;
			return collider != null && collider.TryGetComponent(out piece) && piece.isActiveAndEnabled;
		}
	}
}
