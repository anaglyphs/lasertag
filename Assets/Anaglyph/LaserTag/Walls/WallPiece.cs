using UnityEngine;

namespace Anaglyph.LaserTag.Walls
{
	/// <summary>Which part of the map's walls a collider stands for: a node, or the wall between two.</summary>
	public class WallPiece : MonoBehaviour
	{
		public int Node { get; internal set; }
		public int From { get; internal set; }
		public int To { get; internal set; }

		public bool IsNode => Node != 0;

		public static bool TryGet(Collider collider, out WallPiece piece)
		{
			piece = null;
			return collider != null && collider.TryGetComponent(out piece) && piece.isActiveAndEnabled;
		}
	}
}
