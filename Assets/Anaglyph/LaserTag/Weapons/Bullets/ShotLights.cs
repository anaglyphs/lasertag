using Anaglyph.XR;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>Limits local shot lighting before Unity builds its Forward+ light lists.</summary>
	internal sealed class ShotLights
	{
		private struct ShotLight
		{
			public Light light;
			public Vector3 position;
			public bool impact;
			public float cost;
		}

		private const float ImpactSpacing = 0.5f;
		private readonly ShotLight[] selected;
		private int count;
		private int requested;
		private bool hadRequests;
		private bool ranked;
		private Vector3 eye;
		private Vector3 forward;

		public ShotLights(int limit) => selected = new ShotLight[Mathf.Max(0, limit)];

		public void Offer(Light light, Vector3 position, bool impact = false)
		{
			requested++;
			if (selected.Length == 0 || !LasertagSettings.LightEffectsEnabled ||
			    (impact && HasNearbyImpact(light, position)))
			{
				if (light.enabled) light.enabled = false;
				return;
			}

			ShotLight candidate = new() { light = light, position = position, impact = impact };
			if (count < selected.Length)
			{
				selected[count++] = candidate;
				return;
			}

			if (!ranked) RankLights();
			int worst = 0;
			for (int i = 1; i < count; i++)
				if (selected[i].cost > selected[worst].cost) worst = i;

			candidate.cost = Cost(candidate);
			if (candidate.cost < selected[worst].cost)
			{
				light = selected[worst].light;
				selected[worst] = candidate;
			}
			if (light.enabled) light.enabled = false;
		}

		private bool HasNearbyImpact(Light light, Vector3 position)
		{
			for (int i = 0; i < count; i++)
			{
				ref ShotLight other = ref selected[i];
				if (other.impact && (position - other.position).sqrMagnitude < ImpactSpacing * ImpactSpacing &&
				    light.color == other.light.color) return true;
			}
			return false;
		}

		private void RankLights()
		{
			Camera camera = MainXRRig.Camera;
			if (!camera) camera = Camera.main;
			Transform view = camera ? camera.transform : null;
			eye = view ? view.position : Vector3.zero;
			forward = view ? view.forward : Vector3.zero;
			for (int i = 0; i < count; i++)
				selected[i].cost = Cost(selected[i]);
			ranked = true;
		}

		private float Cost(in ShotLight shot)
		{
			Vector3 delta = shot.position - eye;
			float cost = delta.sqrMagnitude;
			// A light behind the viewer can still reach a visible surface.
			if (Vector3.Dot(delta, forward) < -shot.light.range) cost *= 4f;
			if (shot.impact) cost *= 0.5f;
			if (shot.light.enabled) cost *= 0.8f;
			return cost;
		}

		public void Apply()
		{
			if (requested == 0 && !hadRequests) return;
			using AndroidTrace trace = new("ShotLights.Apply");
			trace.Counter("ShotLights.Requested", requested);
			trace.Counter("ShotLights.Selected", count);
			hadRequests = requested > 0;
			requested = 0;
			for (int i = 0; i < count; i++)
			{
				ref ShotLight shot = ref selected[i];
				if (shot.light && shot.light.gameObject.activeInHierarchy)
				{
					shot.light.transform.position = shot.position;
					if (!shot.light.enabled) shot.light.enabled = true;
				}
				shot = default;
			}
			count = 0;
			ranked = false;
		}

		public void Clear()
		{
			requested = 0;
			for (int i = 0; i < count; i++)
			{
				if (selected[i].light) selected[i].light.enabled = false;
				selected[i] = default;
			}
			count = 0;
			ranked = false;
		}
	}
}
