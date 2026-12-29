using UnityEngine;
using UnityEngine.Rendering;
using static UnityEngine.Object;

namespace Anaglyph.LaserTag.Placement
{
	/// <summary>Draws all parts of a placement preview into depth before adding color at the nearest surface.</summary>
	public sealed class PlacementHologram : System.IDisposable
	{
		private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
		private readonly Material depth;
		private readonly Material color;
		public GameObject Root { get; }

		public PlacementHologram(GameObject visuals, Material material)
		{
			Root = new($"{visuals.name} Hologram");
			Root.SetActive(false);
			if (material == null)
			{
				AddCopy(visuals, null);
				return;
			}

			depth = new(material);
			depth.SetShaderPassEnabled("UniversalForward", false);
			depth.renderQueue = material.renderQueue - 1;
			color = new(material);
			color.SetShaderPassEnabled("SRPDefaultUnlit", false);

			AddCopy(visuals, depth);
			AddCopy(visuals, color);
		}

		public void SetColor(Color tint) => color.SetColor(BaseColorId, tint);

		private void AddCopy(GameObject visuals, Material material)
		{
			GameObject copy = Instantiate(visuals, Root.transform, false);
			foreach (Collider collider in copy.GetComponentsInChildren<Collider>(true))
			{
				collider.enabled = false;
				Destroy(collider);
			}

			foreach (Renderer renderer in copy.GetComponentsInChildren<Renderer>(true))
			{
				renderer.shadowCastingMode = ShadowCastingMode.Off;
				if (material == null) continue;
				Material[] materials = renderer.sharedMaterials;
				System.Array.Fill(materials, material);
				renderer.sharedMaterials = materials;
			}
		}

		public void Dispose()
		{
			if (Root != null)
			{
				Root.SetActive(false);
				Destroy(Root);
			}
			if (depth != null) Destroy(depth);
			if (color != null) Destroy(color);
		}
	}
}
