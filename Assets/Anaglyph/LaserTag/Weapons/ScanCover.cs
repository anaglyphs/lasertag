using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons
{
	/// <summary>Checks one-sided scan triangles from the far end of a weapon's path.</summary>
	public static class ScanCover
	{
		public static int Mask { get; private set; }

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Initialize() => Mask = LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName);

		public static bool TryBackface(Ray ray, float distance, int layers, out RaycastHit nearest)
		{
			nearest = default;
			int scan = layers & Mask;
			if (scan == 0) return false;

			// A chunk can contain several walls. Continue toward the muzzle past each face,
			// offsetting the next origin slightly to avoid hitting the same triangle again.
			bool found = false;
			while (distance > 0 && Physics.Raycast(ray.GetPoint(distance), -ray.direction, out RaycastHit hit,
				       distance, scan, QueryTriggerInteraction.Ignore))
			{
				hit.distance = Mathf.Max(0, distance - hit.distance);
				hit.normal = -hit.normal;
				nearest = hit;
				found = true;
				float remaining = hit.distance - 0.0001f;
				if (remaining >= distance) break;
				distance = remaining;
			}

			return found;
		}
	}
}
