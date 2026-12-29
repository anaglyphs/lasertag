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
	/// <summary>Reveals natural passthrough over scanned areas in the local map editor.</summary>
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
		private Material maskMaterial;
		private bool visible;
		private EnvMesher mesher;
		private ScanCoveragePass coveragePass;

		private void Start()
		{
			mesher = GetComponent<EnvMesher>();
			maskMaterial = new Material(material);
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

		private void OnDestroy() => Destroy(maskMaterial);

		private void HandleScanOpacityChanged(float opacity)
		{
			maskMaterial.SetFloat(OpacityId, opacity);
			if (MaskedOpacity > 0) SetMaskedOpacity(opacity);

			if (visible == (opacity > 0)) return;
			visible = opacity > 0;
			if (visible)
			{
				coveragePass ??= new ScanCoveragePass(maskMaterial);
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
			if (camera != MainXRRig.Camera || camera.cameraType != CameraType.Game) return;
			if (mesher.ChunksVisible || (camera.cullingMask & coveragePass.LayerMask) == 0)
			{
				coveragePass.ClearMask();
				return;
			}

			ScriptableRenderer renderer = camera.TryGetComponent(out UniversalAdditionalCameraData data)
				? data.scriptableRenderer
				: UniversalRenderPipeline.asset.scriptableRenderer;
			renderer.EnqueuePass(coveragePass);
		}

		/// <summary>Writes the union of visible scan triangles to a stereo coverage mask.</summary>
		private sealed class ScanCoveragePass : ScriptableRenderPass
		{
			private static readonly int ViewProjectionId = Shader.PropertyToID("_ScanCoverageVP");
			private readonly Dictionary<RenderTexture, RTHandle> maskTargets = new();
			private int maskLayerId;
			private readonly ShaderTagId shaderTag = new("UniversalForward");
			public int LayerMask { get; } = UnityEngine.LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName);

			private readonly Material material;
			private readonly int coveragePassIndex;
			private readonly int maskPass;
			private readonly int fallbackPass;
			private double? maskMissingSince;
			private bool reportedMissingMask;

			public ScanCoveragePass(Material material)
			{
				this.material = material;
				coveragePassIndex = material.FindPass("ScanCoverage");
				maskPass = material.FindPass("ScanMask");
				fallbackPass = material.FindPass("UnscannedBackground");
				renderPassEvent = RenderPassEvent.BeforeRenderingOpaques;
			}

			/// <summary>Scan surfaces visible to this camera.</summary>
			private sealed class PassData
			{
				public RendererListHandle surfaces;
				public readonly Matrix4x4[] viewProjection = new Matrix4x4[2];
			}

			public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
			{
				UniversalCameraData camera = frameData.Get<UniversalCameraData>();
				RenderTextureDescriptor target = camera.cameraTargetDescriptor;
				if (!camera.xr.enabled || !camera.xr.singlePassEnabled || target.volumeDepth != 2)
				{
					ClearMask();
					return;
				}

				int width = Mathf.Max(1, target.width / 2);
				int height = Mathf.Max(1, target.height / 2);
				bool available = PassthroughStylingFeature.TryGetPassthroughMask(width, height, out RenderTexture left,
					out RenderTexture right, out int layerId);
				// An XR session can replace the swapchains while the editor remains open.
				if (layerId != maskLayerId)
				{
					ReleaseTargets();
					maskLayerId = layerId;
				}
				bool submitted = available && PassthroughStylingFeature.MaskSubmitted;
				SetMaskedOpacity(submitted ? MapEditor.ScanOpacity : 0);
				if (submitted) maskMissingSince = null;
				else maskMissingSince ??= Time.unscaledTimeAsDouble;
				bool fallback = maskMissingSince.HasValue && Time.unscaledTimeAsDouble - maskMissingSince.Value >= 0.5;
				if (!available && !fallback) return;

				TextureHandle coverage = graph.CreateTexture(new TextureDesc(width, height)
				{
					name = "Scan coverage",
					dimension = target.dimension,
					slices = target.volumeDepth,
					vrUsage = target.vrUsage,
					format = GraphicsFormat.R8_UNorm,
					clearBuffer = true,
					clearColor = Color.clear
				});

				RecordCoverage(graph, camera, frameData.Get<UniversalRenderingData>(), frameData.Get<UniversalLightData>(), coverage);
				if (available)
				{
					CopyEye(graph, coverage, left, 0);
					CopyEye(graph, coverage, right, 1);
				}

				if (!fallback) return;
				if (!reportedMissingMask)
				{
					reportedMissingMask = true;
					Debug.LogWarning($"Using scan background tint because {PassthroughStylingFeature.MaskUnavailableReason}.");
				}
				UniversalResourceData resources = frameData.Get<UniversalResourceData>();
				bool flip = SystemInfo.graphicsUVStartsAtTop && resources.isActiveTargetBackBuffer;
				RenderGraphUtils.BlitMaterialParameters background = new(coverage, resources.activeColorTexture,
					flip ? new Vector2(1, -1) : Vector2.one, flip ? Vector2.up : Vector2.zero, material, fallbackPass);
				graph.AddBlitPass(background, passName: "Unscanned background");
			}

			private void RecordCoverage(RenderGraph graph, UniversalCameraData camera, UniversalRenderingData rendering,
				UniversalLightData lights, TextureHandle coverage)
			{
				DrawingSettings drawing = RenderingUtils.CreateDrawingSettings(shaderTag, rendering, camera, lights,
					SortingCriteria.OptimizeStateChanges);
				drawing.overrideMaterial = material;
				drawing.overrideMaterialPassIndex = coveragePassIndex;
				drawing.perObjectData = PerObjectData.None;
				FilteringSettings filter = new(RenderQueueRange.opaque, LayerMask);
				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<PassData>("Scan coverage", out PassData data);

				for (int eye = 0; eye < data.viewProjection.Length; eye++)
					data.viewProjection[eye] = GL.GetGPUProjectionMatrix(camera.GetProjectionMatrix(eye), true) *
					                           camera.GetViewMatrix(eye);

				data.surfaces = graph.CreateRendererList(new RendererListParams(rendering.cullResults, drawing, filter));
				builder.UseRendererList(data.surfaces);
				builder.SetRenderAttachment(coverage, 0, AccessFlags.Write);
				builder.AllowGlobalStateModification(true);
				builder.SetRenderFunc(static (PassData pass, RasterGraphContext ctx) =>
				{
					ctx.cmd.SetGlobalMatrixArray(ViewProjectionId, pass.viewProjection);
					ctx.cmd.DrawRendererList(pass.surfaces);
				});
			}

			private void CopyEye(RenderGraph graph, TextureHandle coverage, RenderTexture target, int eye)
			{
				if (!maskTargets.TryGetValue(target, out RTHandle handle))
				{
					handle = RTHandles.Alloc(target, transferOwnership: false);
					maskTargets.Add(target, handle);
				}

				// OpenXR swapchain images can have the opposite origin to the offscreen scan.
				bool flip = SystemInfo.graphicsUVStartsAtTop &&
					(target.descriptor.flags & RenderTextureCreationFlags.AllowVerticalFlip) == 0;
				RenderGraphUtils.BlitMaterialParameters blit = new(coverage, graph.ImportTexture(handle),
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
