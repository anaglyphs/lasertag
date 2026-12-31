using System;
using System.Collections.Generic;
using Anaglyph.XR;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
using UnityEngine.Rendering.Universal;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>Shows scan markings and natural passthrough over scanned surfaces in the map editor.</summary>
	[RequireComponent(typeof(EnvMesher))]
	public sealed class ScanOverlay : MonoBehaviour
	{
		private static readonly int OpacityId = Shader.PropertyToID("_Opacity");
		public static float MaskedOpacity { get; private set; }
		public static event Action MaskedOpacityChanged = delegate { };

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			MaskedOpacity = 0;
			MaskedOpacityChanged = delegate { };
		}

		private static void SetMaskedOpacity(float opacity)
		{
			if (MaskedOpacity == opacity) return;
			MaskedOpacity = opacity;
			MaskedOpacityChanged.Invoke();
		}

		[SerializeField] private Material material;
		private Material overlayMaterial;
		private bool visible;
		private EnvMesher mesher;
		private ScanCoveragePass coveragePass;

		private void Start()
		{
			mesher = GetComponent<EnvMesher>();
			overlayMaterial = new Material(material);
			Subscribe();
		}

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			MapEditor.ScanOpacityChanged += HandleScanOpacityChanged;
			HandleScanOpacityChanged(MapEditor.ScanOpacity);
		}

		private void OnDisable()
		{
			if (!didStart) return;
			MapEditor.ScanOpacityChanged -= HandleScanOpacityChanged;
			HandleScanOpacityChanged(0);
		}

		private void OnDestroy() => Destroy(overlayMaterial);

		private void HandleScanOpacityChanged(float opacity)
		{
			overlayMaterial.SetFloat(OpacityId, opacity);
			if (MaskedOpacity > 0) SetMaskedOpacity(opacity);

			if (visible == (opacity > 0)) return;
			visible = opacity > 0;
			mesher.SetChunkPreview(visible ? overlayMaterial : null);
			if (visible)
			{
				coveragePass ??= new ScanCoveragePass(overlayMaterial);
				Application.onBeforeRender += PassthroughStylingFeature.RequestPassthroughMaskImages;
				RenderPipelineManager.beginCameraRendering += EnqueueCoveragePass;
			}
			else
			{
				Application.onBeforeRender -= PassthroughStylingFeature.RequestPassthroughMaskImages;
				RenderPipelineManager.beginCameraRendering -= EnqueueCoveragePass;
				coveragePass.ClearMask();
			}
		}

		private void EnqueueCoveragePass(ScriptableRenderContext context, Camera camera)
		{
			if (camera.cameraType is not (CameraType.Game or CameraType.SceneView)) return;
			if (mesher.ChunksVisible || (camera.cullingMask & coveragePass.LayerMask) == 0)
			{
				if (camera == MainXRRig.Camera) coveragePass.ClearMask();
				return;
			}

			ScriptableRenderer renderer = camera.TryGetComponent(out UniversalAdditionalCameraData data)
				? data.scriptableRenderer
				: UniversalRenderPipeline.asset.scriptableRenderer;
			renderer.EnqueuePass(coveragePass);
		}

		/// <summary>Shares the scan depth between the surface outlines and the passthrough mask.</summary>
		private sealed class ScanCoveragePass : ScriptableRenderPass
		{
			private static readonly int ViewProjectionId = Shader.PropertyToID("_ScanBorderVP");
			private static readonly int OutlineId = Shader.PropertyToID("_ScanOutline");
			private static readonly int OutlineSizeId = Shader.PropertyToID("_ScanOutlineSize");
			private readonly Dictionary<RenderTexture, RTHandle> maskTargets = new();
			private int maskLayerId;
			private readonly ShaderTagId shaderTag = new("ScanBorderDepth");
			public int LayerMask { get; } = UnityEngine.LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName);

			private readonly Material material;
			private readonly int outlinePass;
			private readonly int maskPass;
			private readonly int fallbackPass;
			private double? maskMissingSince;
			private bool reportedMissingMask;

			public ScanCoveragePass(Material material)
			{
				this.material = material;
				outlinePass = material.FindPass("ScanOutline");
				maskPass = material.FindPass("ScanMask");
				fallbackPass = material.FindPass("UnscannedBackground");
				renderPassEvent = RenderPassEvent.BeforeRenderingOpaques;
			}

			/// <summary>Scan surfaces projected into the offscreen depth texture.</summary>
			private sealed class DepthData
			{
				public RendererListHandle surfaces;
				public Vector4 outlineSize;
				public readonly Matrix4x4[] viewProjection = new Matrix4x4[2];
			}

			public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
			{
				UniversalCameraData camera = frameData.Get<UniversalCameraData>();
				UniversalRenderingData rendering = frameData.Get<UniversalRenderingData>();
				RenderTextureDescriptor target = camera.cameraTargetDescriptor;
				int width = Mathf.Max(1, target.width / 2);
				int height = Mathf.Max(1, target.height / 2);
				bool stereo = camera.xr.enabled && camera.xr.singlePassEnabled && target.volumeDepth == 2;
				TextureHandle depth = graph.CreateTexture(new TextureDesc(width, height)
				{
					name = "Scan border depth",
					dimension = target.dimension,
					slices = target.volumeDepth,
					vrUsage = target.vrUsage,
					depthBufferBits = DepthBits.Depth16,
					clearBuffer = true
				});

				DrawingSettings drawing = RenderingUtils.CreateDrawingSettings(shaderTag, rendering, camera,
					frameData.Get<UniversalLightData>(), camera.defaultOpaqueSortFlags);
				drawing.perObjectData = PerObjectData.None;
				FilteringSettings filter = new(RenderQueueRange.opaque, LayerMask);

				RendererListHandle borders = graph.CreateRendererList(new RendererListParams(rendering.cullResults, drawing, filter));
				RecordDepth(graph, camera, borders, depth, stereo);
				RecordOutline(graph, depth);

				if (camera.camera != MainXRRig.Camera) return;
				if (stereo) RecordMask(graph, frameData.Get<UniversalResourceData>(), depth, width, height);
				else ClearMask();
			}

			private static void RecordDepth(RenderGraph graph, UniversalCameraData camera, RendererListHandle surfaces,
				TextureHandle depth, bool stereo)
			{
				TextureDesc desc = depth.GetDescriptor(graph);
				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<DepthData>("Scan depth", out DepthData data);
				data.surfaces = surfaces;
				data.outlineSize = new Vector4(1f / desc.width, 1f / desc.height, desc.width, desc.height);
				// The eye buffer and the offscreen depth texture can have opposite Y orientations.
				for (int eye = 0; eye < data.viewProjection.Length; eye++)
				{
					int view = stereo ? eye : 0;
					data.viewProjection[eye] = GL.GetGPUProjectionMatrix(camera.GetProjectionMatrix(view), true) *
					                           camera.GetViewMatrix(view);
				}

				builder.UseRendererList(data.surfaces);
				builder.SetRenderAttachmentDepth(depth, AccessFlags.Write);
				builder.AllowGlobalStateModification(true);
				builder.SetRenderFunc(static (DepthData pass, RasterGraphContext ctx) =>
				{
					ctx.cmd.SetGlobalMatrixArray(ViewProjectionId, pass.viewProjection);
					ctx.cmd.SetGlobalVector(OutlineSizeId, pass.outlineSize);
					ctx.cmd.DrawRendererList(pass.surfaces);
				});
			}

			private void RecordOutline(RenderGraph graph, TextureHandle depth)
			{
				TextureDesc desc = depth.GetDescriptor(graph);
				desc.name = "Scan outline";
				desc.format = GraphicsFormat.R8G8B8A8_UNorm;
				desc.clearBuffer = false;
				TextureHandle outline = graph.CreateTexture(desc);
				RenderGraphUtils.BlitMaterialParameters blit = new(depth, outline, material, outlinePass);
				using IBaseRenderGraphBuilder builder = graph.AddBlitPass(blit, passName: "Scan outline", returnBuilder: true);
				builder.SetGlobalTextureAfterPass(outline, OutlineId);
			}

			private void RecordMask(RenderGraph graph, UniversalResourceData resources, TextureHandle depth, int width, int height)
			{
				bool available = PassthroughStylingFeature.TryGetPassthroughMask(width, height, out RenderTexture left,
					out RenderTexture right, out int layerId);
				// An XR session can replace the swapchains while the editor remains open.
				if (layerId != maskLayerId)
				{
					ReleaseTargets();
					maskLayerId = layerId;
				}
				if (available)
				{
					CopyEye(graph, depth, left, 0);
					CopyEye(graph, depth, right, 1);
				}

				if (available && PassthroughStylingFeature.MaskSubmitted)
				{
					maskMissingSince = null;
					SetMaskedOpacity(MapEditor.ScanOpacity);
					return;
				}

				SetMaskedOpacity(0);
				maskMissingSince ??= Time.unscaledTimeAsDouble;
				if (Time.unscaledTimeAsDouble - maskMissingSince.Value < 0.5) return;
				if (!reportedMissingMask)
				{
					reportedMissingMask = true;
					Debug.LogWarning($"Using scan background tint because {PassthroughStylingFeature.MaskUnavailableReason}.");
				}
				DrawFallback(graph, resources);
			}

			/// <summary>Background drawn before opaque scan surfaces replace it with their own alpha.</summary>
			private sealed class BackgroundData
			{
				public Material material;
				public int shaderPass;
			}

			private void DrawFallback(RenderGraph graph, UniversalResourceData resources)
			{
				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<BackgroundData>(
					"Unscanned background", out BackgroundData data);
				data.material = material;
				data.shaderPass = fallbackPass;
				builder.SetRenderAttachment(resources.activeColorTexture, 0, AccessFlags.ReadWrite);
				builder.SetRenderFunc(static (BackgroundData pass, RasterGraphContext ctx) =>
					ctx.cmd.DrawProcedural(Matrix4x4.identity, pass.material, pass.shaderPass, MeshTopology.Triangles, 3, 1));
			}

			private void CopyEye(RenderGraph graph, TextureHandle depth, RenderTexture target, int eye)
			{
				if (!maskTargets.TryGetValue(target, out RTHandle handle))
				{
					handle = RTHandles.Alloc(target, transferOwnership: false);
					maskTargets.Add(target, handle);
				}

				// OpenXR swapchain images can have the opposite origin to the offscreen scan.
				bool flip = SystemInfo.graphicsUVStartsAtTop &&
					(target.descriptor.flags & RenderTextureCreationFlags.AllowVerticalFlip) == 0;
				RenderGraphUtils.BlitMaterialParameters blit = new(depth, graph.ImportTexture(handle),
					flip ? new Vector2(1, -1) : Vector2.one, flip ? Vector2.up : Vector2.zero, material, maskPass)
				{
					sourceSlice = eye,
					numSlices = 1
				};
				graph.AddBlitPass(blit, passName: "Scan mask");
			}

			private void ReleaseTargets()
			{
				foreach (RTHandle handle in maskTargets.Values) handle.Release();
				maskTargets.Clear();
			}

			public void ClearMask()
			{
				maskMissingSince = null;
				reportedMissingMask = false;
				SetMaskedOpacity(0);
				ReleaseTargets();
				maskLayerId = 0;
				PassthroughStylingFeature.ClearPassthroughMask();
			}
		}
	}
}
