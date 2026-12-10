using UnityEngine;

namespace Anaglyph.LaserTag.Placement
{
	/// <summary>
	/// Marks a prefab as something players can place, with the spot it needs and the part of it
	/// shown as a hologram while aiming. Its pivot is the center of the face resting on the surface.
	/// </summary>
	public class Placeable : MonoBehaviour
	{
		[SerializeField] private PlacementRules rules = PlacementRules.Default;
		public PlacementRules Rules => rules;

		[Tooltip("A child holding only renderers, copied as the placement hologram.")]
		[SerializeField] private GameObject visuals;
		public GameObject Visuals => visuals;

		private void Reset()
		{
			rules = PlacementRules.Default;
			int environment = LayerMask.GetMask("EnvironmentMesh");
			if (environment != 0) rules.supportLayers = environment;
		}

		private void OnDrawGizmosSelected()
		{
			bool wallOnly = rules.surfaces == PlacementSurface.Wall;
			Vector3 outLocal = wallOnly ? Vector3.forward : Vector3.up;
			float outSize = wallOnly ? rules.size.z : rules.size.y;

			Gizmos.matrix = Matrix4x4.TRS(transform.position, transform.rotation, Vector3.one);
			Gizmos.color = Color.cyan;
			Gizmos.DrawWireCube(outLocal * (outSize / 2), rules.size);

			Vector3 padding = (Vector3.one - outLocal) * (rules.clearance * 2) + outLocal * rules.clearance;
			Gizmos.color = new Color(0, 1, 1, 0.25f);
			Gizmos.DrawWireCube(outLocal * ((outSize + rules.clearance) / 2), rules.size + padding);
		}
	}
}
