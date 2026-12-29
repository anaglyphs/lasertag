using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.NativeTypes;

namespace Anaglyph.XR
{
	/// <summary>Projects passthrough onto one tracked mesh above the reconstructed camera layer.</summary>
	public sealed partial class PassthroughStylingFeature
	{
		private const string TriangleMeshExtension = "XR_FB_triangle_mesh";
		private static readonly XrEndFrame endFrameHook = EndFrameHook;
		private static readonly IntPtr endFrameHookPointer = Marshal.GetFunctionPointerForDelegate(endFrameHook);
		private static XrEndFrame originalEndFrame;
		private static ProjectionApi projectionApi;
		private static volatile ProjectedSurface surface;
		private static volatile bool projectionFailed;

		public static bool SupportsProjection => projectionApi != null && originalEndFrame != null;

		private static void InitializeProjection(ulong instance)
		{
			if (!OpenXRRuntime.IsExtensionEnabled(TriangleMeshExtension)) return;

			ProjectionApi api = new();
			if (TryGetFunction(instance, "xrCreateTriangleMeshFB", out api.createMesh) &&
				TryGetFunction(instance, "xrDestroyTriangleMeshFB", out api.destroyMesh) &&
				TryGetFunction(instance, "xrCreateGeometryInstanceFB", out api.createGeometry) &&
				TryGetFunction(instance, "xrDestroyGeometryInstanceFB", out api.destroyGeometry) &&
				TryGetFunction(instance, "xrGeometryInstanceSetTransformFB", out api.setTransform) &&
				TryGetFunction(instance, DestroyLayerFunctionName, out originalDestroyLayer))
				projectionApi = api;
		}

		protected override void OnSessionEnd(ulong xrSession) => ClearProjectedSurface();
		protected override void OnSessionDestroy(ulong xrSession) => ClearProjectedSurface();
		protected override void OnAppSpaceChange(ulong xrSpace) => ClearProjectedSurface();

		public static void ProjectSurface(Mesh mesh, Matrix4x4 meshToLocal, Pose trackingPose)
		{
			if (!SupportsProjection) return;
			lock (sync)
			{
				if (projectionFailed)
				{
					ReleaseSurface();
					return;
				}
				if (surface != null && surface.source != mesh) ClearProjectedSurface();
				if (surface != null)
				{
					surface.pose = new XrPosef(trackingPose);
					return;
				}

				ulong space = GetCurrentAppSpace();
				if (space == 0) return;
				foreach ((ulong handle, LayerState state) in layers)
				{
					if (!state.reconstruction) continue;
					ProjectedSurface candidate = new(mesh, handle, state.session, space, trackingPose);
					if (candidate.Create(meshToLocal, state.passthrough))
						surface = candidate;
					else
					{
						candidate.Dispose();
						projectionFailed = true;
					}
					return;
				}
			}
		}

		public static void ClearProjectedSurface()
		{
			lock (sync)
			{
				ReleaseSurface();
				projectionFailed = false;
			}
		}

		private static void ReleaseSurface()
		{
			ProjectedSurface previous = surface;
			if (previous == null) return;
			surface = null;
			// Only teardown needs to wait for the compositor to finish reading the layer.
			lock (previous) previous.Dispose();
		}

		[AOT.MonoPInvokeCallback(typeof(XrEndFrame))]
		private static XrResult EndFrameHook(ulong session, ref FrameEndInfo frame)
		{
			ProjectedSurface current = surface;
			if (current != null && current.session == session && frame.layerCount > 0)
			{
				XrPosef pose;
				lock (sync) pose = current.pose;
				lock (current)
				{
					FrameEndInfo augmented = frame;
					if (current == surface && !projectionFailed && current.InsertAfterBackground(ref augmented, pose))
					{
						XrResult result = originalEndFrame(session, ref augmented);
						if ((int)result < 0)
						{
							projectionFailed = true;
							Debug.LogWarning($"Projected passthrough disabled after xrEndFrame returned {result}");
						}
						return result;
					}
				}
			}
			return originalEndFrame(session, ref frame);
		}

		/// <summary>Native objects owned by the projected layer, shared between the game and render threads.</summary>
		private sealed class ProjectedSurface : IDisposable
		{
			public readonly Mesh source;
			public readonly ulong background;
			public readonly ulong session;
			public XrPosef pose;
			private readonly ulong space;
			private ulong layer;
			private ulong mesh;
			private ulong geometry;
			private IntPtr composition;
			private IntPtr projectionTint;
			private IntPtr layerList;
			private const int MaxLayers = 32;
			private static readonly int LayerOffset = Marshal.OffsetOf<PassthroughComposition>(
				nameof(PassthroughComposition.layer)).ToInt32();

			public ProjectedSurface(Mesh source, ulong background, ulong session, ulong space, Pose trackingPose)
			{
				this.source = source;
				this.background = background;
				this.session = session;
				this.space = space;
				pose = new XrPosef(trackingPose);
			}

			public bool Create(Matrix4x4 meshToLocal, ulong passthrough)
			{
				if (!UploadMesh(meshToLocal)) return false;
				XrPassthroughLayerCreateInfo info = new()
				{
					type = (int)XrStructureType.PassthroughLayerCreateInfoFB,
					passthrough = passthrough,
					flags = 1, // XR_PASSTHROUGH_IS_RUNNING_AT_CREATION_BIT_FB
					purpose = 1 // XR_PASSTHROUGH_LAYER_PURPOSE_PROJECTED_FB
				};
				if (!Succeeded(CreatePassthroughLayerHook(session, ref info, out layer), CreateLayerFunctionName))
					return false;

				GeometryCreateInfo geometryInfo = new()
				{
					type = XrStructureType.GeometryInstanceCreateInfoFB,
					layer = layer,
					mesh = mesh,
					baseSpace = space,
					pose = pose,
					scale = Vector3.one
				};
				if (!Succeeded(projectionApi.createGeometry(session, ref geometryInfo, out geometry),
					"xrCreateGeometryInstanceFB")) return false;

				// Highlight the projected camera image, including dark pixels, without changing coverage.
				if (OpenXRRuntime.IsExtensionEnabled("XR_KHR_composition_layer_color_scale_bias"))
				{
					LayerColorScaleBias red = new()
					{
						type = XrStructureType.CompositionLayerColorScaleBiasKHR,
						scale = new XrColor(0.6f, 0, 0, 1),
						bias = new XrColor(0.4f, 0, 0, 0)
					};
					projectionTint = Marshal.AllocHGlobal(Marshal.SizeOf<LayerColorScaleBias>());
					Marshal.StructureToPtr(red, projectionTint, false);
				}
				else
					Debug.LogWarning("Projected passthrough is running without the red tint. Layer color scaling is unavailable.");

				PassthroughComposition projected = new()
				{
					type = XrStructureType.CompositionLayerPassthroughFB,
					next = projectionTint,
					flags = XrCompositionLayerFlags.SourceAlpha,
					layer = layer
				};
				composition = Marshal.AllocHGlobal(Marshal.SizeOf<PassthroughComposition>());
				Marshal.StructureToPtr(projected, composition, false);
				layerList = Marshal.AllocHGlobal(MaxLayers * IntPtr.Size);
				return true;
			}

			private bool UploadMesh(Matrix4x4 meshToLocal)
			{
				Vector3[] vertices = source.vertices;
				for (int i = 0; i < vertices.Length; i++)
				{
					Vector3 point = meshToLocal.MultiplyPoint3x4(vertices[i]);
					vertices[i] = new Vector3(point.x, point.y, -point.z);
				}

				int[] indices = source.triangles;
				GCHandle points = GCHandle.Alloc(vertices, GCHandleType.Pinned);
				GCHandle triangles = GCHandle.Alloc(indices, GCHandleType.Pinned);
				try
				{
					TriangleMeshCreateInfo info = new()
					{
						type = XrStructureType.TriangleMeshCreateInfoFB,
						windingOrder = 1, // XR_WINDING_ORDER_CW_FB
						vertexCount = (uint)vertices.Length,
						vertexBuffer = points.AddrOfPinnedObject(),
						triangleCount = (uint)(indices.Length / 3),
						indexBuffer = triangles.AddrOfPinnedObject()
					};
					return Succeeded(projectionApi.createMesh(session, ref info, out mesh), "xrCreateTriangleMeshFB");
				}
				finally
				{
					triangles.Free();
					points.Free();
				}
			}

			public bool InsertAfterBackground(ref FrameEndInfo frame, XrPosef framePose)
			{
				// OpenXR owns the incoming array. Preserve all layers and extension chains in order.
				if (frame.layerCount >= MaxLayers) return false;
				int count = 0;
				bool inserted = false;
				for (int i = 0; i < frame.layerCount; i++)
				{
					IntPtr entry = Marshal.ReadIntPtr(frame.layers, i * IntPtr.Size);
					Marshal.WriteIntPtr(layerList, count++ * IntPtr.Size, entry);
					if (inserted || Marshal.ReadInt32(entry) != (int)XrStructureType.CompositionLayerPassthroughFB)
						continue;
					if (unchecked((ulong)Marshal.ReadInt64(entry, LayerOffset)) != background) continue;
					Marshal.WriteIntPtr(layerList, count++ * IntPtr.Size, composition);
					inserted = true;
				}
				if (!inserted) return false;

				GeometryTransform transform = new()
				{
					type = XrStructureType.GeometryInstanceTransformFB,
					baseSpace = space,
					time = frame.displayTime,
					pose = framePose,
					scale = Vector3.one
				};
				if (!Succeeded(projectionApi.setTransform(geometry, ref transform), "xrGeometryInstanceSetTransformFB"))
				{
					projectionFailed = true;
					return false;
				}

				frame.layers = layerList;
				frame.layerCount++;
				return true;
			}

			private static bool Succeeded(XrResult result, string operation)
			{
				if (result == XrResult.Success) return true;
				Debug.LogWarning($"Projected passthrough unavailable. {operation} returned {result}");
				return false;
			}

			public void Dispose()
			{
				if (geometry != 0) projectionApi.destroyGeometry(geometry);
				if (layer != 0) DestroyPassthroughLayerHook(layer);
				if (mesh != 0) projectionApi.destroyMesh(mesh);
				Marshal.FreeHGlobal(composition);
				Marshal.FreeHGlobal(projectionTint);
				Marshal.FreeHGlobal(layerList);
			}
		}

		/// <summary>Optional functions from XR_FB_triangle_mesh and XR_FB_passthrough.</summary>
		private sealed class ProjectionApi
		{
			public CreateMesh createMesh;
			public DestroyHandle destroyMesh;
			public CreateGeometry createGeometry;
			public DestroyHandle destroyGeometry;
			public SetTransform setTransform;
		}

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate XrResult XrEndFrame(ulong session, ref FrameEndInfo frame);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate XrResult CreateMesh(ulong session, ref TriangleMeshCreateInfo info, out ulong mesh);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate XrResult CreateGeometry(ulong session, ref GeometryCreateInfo info, out ulong geometry);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate XrResult DestroyHandle(ulong handle);

		[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
		private delegate XrResult SetTransform(ulong geometry, ref GeometryTransform transform);

		[StructLayout(LayoutKind.Sequential)]
		private struct FrameEndInfo
		{
			public XrStructureType type;
			public IntPtr next;
			public long displayTime;
			public int environmentBlendMode;
			public uint layerCount;
			public IntPtr layers;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct PassthroughComposition
		{
			public XrStructureType type;
			public IntPtr next;
			public XrCompositionLayerFlags flags;
			public ulong space;
			public ulong layer;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct LayerColorScaleBias
		{
			public XrStructureType type;
			public IntPtr next;
			public XrColor scale;
			public XrColor bias;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct TriangleMeshCreateInfo
		{
			public XrStructureType type;
			public IntPtr next;
			public ulong flags;
			public int windingOrder;
			public uint vertexCount;
			public IntPtr vertexBuffer;
			public uint triangleCount;
			public IntPtr indexBuffer;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct GeometryCreateInfo
		{
			public XrStructureType type;
			public IntPtr next;
			public ulong layer;
			public ulong mesh;
			public ulong baseSpace;
			public XrPosef pose;
			public Vector3 scale;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct GeometryTransform
		{
			public XrStructureType type;
			public IntPtr next;
			public ulong baseSpace;
			public long time;
			public XrPosef pose;
			public Vector3 scale;
		}
	}
}
