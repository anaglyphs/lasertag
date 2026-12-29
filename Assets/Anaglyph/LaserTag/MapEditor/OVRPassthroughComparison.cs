using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Anaglyph.LaserTag.MapEditor
{
	internal sealed class OVRPassthroughComparison : IDisposable
	{
		private const OVRPlugin.OverlayShape Shape = OVRPlugin.OverlayShape.SurfaceProjectedPassthrough;
		private static readonly OVRPlugin.Vector3f UnitScale = new() { x = 1, y = 1, z = 1 };
		private static readonly Matrix4x4 FlipZ = Matrix4x4.Scale(new Vector3(1, 1, -1));

		private readonly double started = Time.realtimeSinceStartupAsDouble;
		private readonly bool ownsPassthrough;
		private GCHandle layerHandle;
		private int layerId;
		private bool failed;
		private (ulong mesh, ulong instance)[] surfaces = Array.Empty<(ulong, ulong)>();

		public string Status { get; private set; } = "Starting OVRPlugin";

		public OVRPassthroughComparison()
		{
			if (OVRPlugin.IsInsightPassthroughInitialized()) return;
			ownsPassthrough = OVRPlugin.InitializeInsightPassthrough();
			if (!ownsPassthrough) Fail("OVRPlugin init failed");
		}

		private void Fail(string message)
		{
			Status = message;
			failed = true;
			Debug.LogWarning($"{message} (passthrough state {OVRPlugin.GetInsightPassthroughInitializationState()})");
		}

		public bool TryPrepareLayer()
		{
			if (failed) return false;
			if (layerId > 0) return true;
			if (Time.realtimeSinceStartupAsDouble - started > 3)
			{
				Fail("OVRPlugin timed out");
				return false;
			}
			if (!OVRPlugin.IsInsightPassthroughInitialized()) return false;

			if (!layerHandle.IsAllocated)
			{
				OVRPlugin.LayerDesc description = OVRPlugin.CalculateLayerDesc(Shape, OVRPlugin.LayerLayout.Mono,
					default, 1, 1, OVRPlugin.EyeTextureFormat.R8G8B8A8_sRGB, (int)OVRPlugin.LayerFlags.TextureOriginAtBottomLeft);
				// OVRPlugin writes the layer ID into the same pinned storage used for teardown.
				layerHandle = GCHandle.Alloc(0, GCHandleType.Pinned);
				if (!OVRPlugin.EnqueueSetupLayer(description, 0, layerHandle.AddrOfPinnedObject()))
				{
					layerHandle.Free();
					Fail("OVRPlugin layer failed");
					return false;
				}
			}

			layerId = (int)layerHandle.Target;
			return layerId > 0;
		}

		public void SetGeometry(Mesh mesh, bool split, Matrix4x4 trackingFromMesh)
		{
			ClearGeometry();
			Vector3[] vertices = mesh.vertices;
			int[] indices = mesh.triangles;
			surfaces = new (ulong, ulong)[split ? indices.Length / 3 : 1];
			for (int i = 0; i < surfaces.Length; i++)
			{
				int first = i * 3;
				Vector3[] points = split ? new[]
				{
					vertices[indices[first]], vertices[indices[first + 1]], vertices[indices[first + 2]]
				} : vertices;
				int[] triangles = split ? new[] { 0, 1, 2 } : indices;
				if (!OVRPlugin.CreateInsightTriangleMesh(layerId, points, triangles, out surfaces[i].mesh) ||
					!OVRPlugin.AddInsightPassthroughSurfaceGeometry(layerId, surfaces[i].mesh,
						FlipZ * trackingFromMesh, out surfaces[i].instance))
				{
					Debug.LogWarning($"OVRPlugin rejected surface {i + 1} of {surfaces.Length} on layer {layerId}");
					ClearGeometry();
					return;
				}
			}
			Debug.Log($"OVRPlugin layer {layerId} has {surfaces.Length} instances with {indices.Length / 3} triangles total");
		}

		public bool Submit(Matrix4x4 trackingFromMesh, Color tint)
		{
			if (surfaces.Length == 0) return false;
			Matrix4x4 transform = FlipZ * trackingFromMesh;
			foreach ((ulong _, ulong instance) in surfaces)
			{
				if (!OVRPlugin.UpdateInsightPassthroughGeometryTransform(instance, transform)) return false;
			}

			return OVRPlugin.EnqueueSubmitLayer(true, false, true, IntPtr.Zero, IntPtr.Zero, layerId, 0,
				OVRPlugin.Posef.identity, UnitScale, shape: Shape, overridePerLayerColorScaleAndOffset: true,
				colorScale: tint);
		}

		private void ClearGeometry()
		{
			foreach ((ulong mesh, ulong instance) in surfaces)
			{
				if (instance != 0) OVRPlugin.DestroyInsightPassthroughGeometryInstance(instance);
				if (mesh != 0) OVRPlugin.DestroyInsightTriangleMesh(mesh);
			}
			surfaces = Array.Empty<(ulong, ulong)>();
		}

		public void Dispose()
		{
			ClearGeometry();
			if (layerHandle.IsAllocated)
			{
				OVRPlugin.EnqueueSubmitLayer(true, false, false, IntPtr.Zero, IntPtr.Zero, -1, 0,
					OVRPlugin.Posef.identity, UnitScale, shape: Shape);
				OVRPlugin.EnqueueDestroyLayer(layerHandle.AddrOfPinnedObject());
				layerHandle.Free();
			}
			if (ownsPassthrough) OVRPlugin.ShutdownInsightPassthrough();
		}
	}
}
