using Anaglyph.LaserTag.Walls;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;

namespace Anaglyph.LaserTag
{
	/// <summary>Solid surfaces that block or reflect sound in the current room.</summary>
	public static class SoundSurfaces
	{
		// Impacts sit on the surface itself. Only an obstruction before the impact counts.
		public const float SourceClearance = 0.01f;

		public static int Mask { get; private set; }

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Initialize() =>
			Mask = LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName, WallPiece.SolidLayerName);

		public static bool Probe(Vector3 origin, Vector3 direction, float distance, out RaycastHit hit) =>
			Physics.Raycast(origin, direction, out hit, distance, Mask, QueryTriggerInteraction.Ignore);

		public static bool Blocks(Vector3 from, Vector3 to) =>
			EnvPathField.TryGetBlocker(from, to, Mask, out _);

		public static bool BlocksSource(Vector3 from, Vector3 source, out RaycastHit hit) =>
			EnvPathField.TryGetBlocker(from, Vector3.MoveTowards(source, from, SourceClearance), Mask, out hit);
	}
}
