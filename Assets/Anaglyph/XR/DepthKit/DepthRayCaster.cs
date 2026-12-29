using System;
using System.Collections.Generic;
using Anaglyph.GPU;
using UnityEngine;
using UnityEngine.Rendering;

namespace Anaglyph.XR.DepthKit
{
	/// <summary>
	/// Finds where rays first meet the surface in a live or captured depth frame. Rays the
	/// depth sensor does not see, or that only slip behind an object's edge, find nothing.
	/// </summary>
	public sealed class DepthRayCaster : IDisposable
	{
		private static readonly int rayCountID = Shader.PropertyToID("rayCount");
		private static readonly int rayRangeID = Shader.PropertyToID("rayRange");
		private static readonly int surfaceToleranceID = Shader.PropertyToID("surfaceTolerance");
		private static readonly int rayOriginsID = Shader.PropertyToID("rayOrigins");
		private static readonly int rayDirectionsID = Shader.PropertyToID("rayDirections");
		private static readonly int rayHitsID = Shader.PropertyToID("rayHits");

		private readonly ComputeShader compute;
		private readonly ComputeKernel castKernel;
		private readonly int capacity;
		private readonly ComputeBuffer origins, directions, hits;
		private readonly Vector4[] originData, directionData;
		private readonly Matrix4x4[] capturedProjection = new Matrix4x4[2];
		private readonly Matrix4x4[] capturedTrackingView = new Matrix4x4[2];
		private readonly Matrix4x4[] liveTrackingView = new Matrix4x4[2];
		private RenderTexture capturedDepth;
		private bool captured;
		private bool casting;
		private bool disposed;

		/// <summary>Meters along each ray searched: nearest, farthest.</summary>
		public Vector2 RayRange { get; set; } = new(0.2f, 8f);

		/// <summary>Meters a hit may sit off the surface: constant, and per meter of range.</summary>
		public Vector2 SurfaceTolerance { get; set; } = new(0.03f, 0.03f);

		public DepthRayCaster(ComputeShader compute, int capacity)
		{
			this.compute = compute;
			this.capacity = capacity;
			castKernel = new ComputeKernel(compute, "CastRays");
			origins = new ComputeBuffer(capacity, sizeof(float) * 4);
			directions = new ComputeBuffer(capacity, sizeof(float) * 4);
			hits = new ComputeBuffer(capacity, sizeof(float) * 4);
			originData = new Vector4[capacity];
			directionData = new Vector4[capacity];
		}

		public static bool CanCast => DepthKitDriver.DepthAvailable && DepthKitDriver.Instance != null && DepthKitDriver.Instance.DepthTex != null;

		public bool TryCaptureTrackingFrame(out long timestampNs)
		{
			captured = false;
			timestampNs = 0;
			if (disposed || casting || !CanCast || (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0)
				return false;

			DepthKitDriver depth = DepthKitDriver.Instance;
			if (depth.DepthTex is not RenderTexture source || !source.IsCreated() || !MainXRRig.TrackingSpace)
				return false;
			if (!capturedDepth || capturedDepth.width != source.width || capturedDepth.height != source.height)
			{
				if (capturedDepth) UnityEngine.Object.Destroy(capturedDepth);
				capturedDepth = new RenderTexture(source.descriptor) { name = "DepthKit Captured Depth" };
			}
			if (!capturedDepth.IsCreated() && !capturedDepth.Create()) return false;

			// A depth-only texture needs a full copy. The rig may move before the rays are ready.
			Graphics.CopyTexture(source, capturedDepth);
			for (int eye = 0; eye < 2; eye++)
			{
				capturedProjection[eye] = depth.Proj[eye];
				capturedTrackingView[eye] = depth.View[eye] * depth.TrackingToWorld;
			}
			timestampNs = depth.FrameTimestampNs;
			captured = true;
			return true;
		}

		private enum Frame { World, Tracking, CapturedTracking }

		public Awaitable<Vector4[]> CastCapturedAsync(IReadOnlyList<Ray> trackingRays) => CastAsync(trackingRays, Frame.CapturedTracking);
		public Awaitable<Vector4[]> CastTrackingAsync(IReadOnlyList<Ray> trackingRays) => CastAsync(trackingRays, Frame.Tracking);

		/// <summary>
		/// One world-space hit per ray, at most <c>capacity</c> rays, w = 1 where it met a surface.
		/// Null when there is no depth frame to cast against.
		/// </summary>
		public Awaitable<Vector4[]> CastAsync(IReadOnlyList<Ray> rays) => CastAsync(rays, Frame.World);

		private async Awaitable<Vector4[]> CastAsync(IReadOnlyList<Ray> rays, Frame frame)
		{
			if (disposed || casting || !origins.IsValid()) return null;
			bool useCapture = frame == Frame.CapturedTracking;
			if (useCapture)
			{
				if (!captured || !capturedDepth || !capturedDepth.IsCreated()) return null;
				captured = false;
			}
			else if (!CanCast) return null;

			int count = Mathf.Min(rays.Count, capacity);
			if (count == 0) return Array.Empty<Vector4>();
			for (int i = 0; i < count; i++)
			{
				originData[i] = rays[i].origin;
				directionData[i] = rays[i].direction;
			}

			DepthKitDriver depth = DepthKitDriver.Instance;
			Matrix4x4[] view = useCapture ? capturedTrackingView : depth.View;
			if (frame == Frame.Tracking)
			{
				for (int eye = 0; eye < 2; eye++)
					liveTrackingView[eye] = depth.View[eye] * depth.TrackingToWorld;
				view = liveTrackingView;
			}
			origins.SetData(originData, 0, 0, count);
			directions.SetData(directionData, 0, 0, count);
			compute.SetInt(rayCountID, count);
			compute.SetVector(rayRangeID, RayRange);
			compute.SetVector(surfaceToleranceID, SurfaceTolerance);
			compute.SetMatrixArray(DepthKitDriver.projID, useCapture ? capturedProjection : depth.Proj);
			compute.SetMatrixArray(DepthKitDriver.viewID, view);
			castKernel.Bind(DepthKitDriver.depthTexID, useCapture ? capturedDepth : depth.DepthTex);
			castKernel.Bind(rayOriginsID, origins);
			castKernel.Bind(rayDirectionsID, directions);
			castKernel.Bind(rayHitsID, hits);
			castKernel.DispatchFit(count, 1);

			casting = true;
			try
			{
				AsyncGPUReadbackRequest readback = await AsyncGPUReadback.RequestAsync(hits, count * sizeof(float) * 4, 0);
				if (disposed || readback.hasError || !hits.IsValid()) return null;
				return readback.GetData<Vector4>().ToArray();
			}
			finally
			{
				casting = false;
				if (disposed) Release();
			}
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			if (!casting) Release();
		}

		private void Release()
		{
			if (capturedDepth) UnityEngine.Object.Destroy(capturedDepth);
			origins?.Release();
			directions?.Release();
			hits?.Release();
		}
	}
}
