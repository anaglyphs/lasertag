using System;
using System.Collections.Generic;
using Anaglyph.XR;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
using UnityEngine.Rendering.Universal;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>Shows scanned surfaces while the local map editor is open.</summary>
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
		private Material preview;
		private bool visible;
		private EnvMesher mesher;
		private ScanBorderPass borderPass;

		private void Start()
		{
			mesher = GetComponent<EnvMesher>();
			preview = new Material(material);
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

		private void OnDestroy() => Destroy(preview);

		private void HandleScanOpacityChanged(float opacity)
		{
			preview.SetFloat(OpacityId, opacity);
			if (MaskedOpacity > 0) SetMaskedOpacity(opacity);

			if (visible == (opacity > 0)) return;
			visible = opacity > 0;
			mesher.SetChunkPreview(visible ? preview : null);
			if (visible)
			{
				borderPass ??= new ScanBorderPass(preview);
				Application.onBeforeRender += PassthroughStylingFeature.RequestPassthroughMaskImages;
				RenderPipelineManager.beginCameraRendering += EnqueueBorderPass;
			}
			else
			{
				Application.onBeforeRender -= PassthroughStylingFeature.RequestPassthroughMaskImages;
				RenderPipelineManager.beginCameraRendering -= EnqueueBorderPass;
				borderPass.ClearMask();
			}
		}

		private void EnqueueBorderPass(ScriptableRenderContext context, Camera camera)
		{
			if (mesher.ChunksVisible || (camera.cullingMask & borderPass.LayerMask) == 0)
			{
				if (camera == MainXRRig.Camera) borderPass.ClearMask();
				return;
			}
			if (camera.cameraType is not (CameraType.Game or CameraType.SceneView)) return;

			ScriptableRenderer renderer = camera.TryGetComponent(out UniversalAdditionalCameraData data)
				? data.scriptableRenderer
				: UniversalRenderPipeline.asset.scriptableRenderer;
			renderer.EnqueuePass(borderPass);
		}

		/// <summary>Renders the scan alone so borders follow its silhouettes and gaps.</summary>
		private sealed class ScanBorderPass : ScriptableRenderPass
		{
			private static readonly int ViewProjectionId = Shader.PropertyToID("_ScanBorderVP");
			private readonly Dictionary<RenderTexture, RTHandle> maskTargets = new();
			private readonly ShaderTagId shaderTag = new("ScanBorderDepth");
			private readonly int depthId = Shader.PropertyToID("_ScanBorderDepth");
			public int LayerMask { get; } = UnityEngine.LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName);

			private readonly Material preview;
			private readonly int maskPass;
			private readonly int fallbackPass;
			private double? maskMissingSince;
			private bool reportedMissingMask;

			public ScanBorderPass(Material preview)
			{
				this.preview = preview;
				maskPass = preview.FindPass("ScanMask");
				fallbackPass = preview.FindPass("UnscannedBackground");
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
				UniversalRenderingData rendering = frameData.Get<UniversalRenderingData>();
				RenderTextureDescriptor target = camera.cameraTargetDescriptor;
				int width = Mathf.Max(1, target.width / 2);
				int height = Mathf.Max(1, target.height / 2);
				bool stereo = camera.xr.enabled && camera.xr.singlePassEnabled;
				TextureHandle depth = graph.CreateTexture(new TextureDesc(width, height)
				{
					name = "Scan border depth",
					dimension = target.dimension,
					slices = target.volumeDepth,
					vrUsage = target.vrUsage,
					depthBufferBits = DepthBits.Depth16,
					clearBuffer = true
				});

				RecordBorders(graph, camera, rendering, frameData.Get<UniversalLightData>(), depth, stereo);
				if (camera.camera != MainXRRig.Camera) return;
				if (!stereo || target.volumeDepth != 2)
				{
					ClearMask();
					return;
				}

				bool available = PassthroughStylingFeature.TryGetPassthroughMask(width, height, out RenderTexture left,
					out RenderTexture right);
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
				DrawFallback(graph, frameData.Get<UniversalResourceData>());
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
				data.material = preview;
				data.shaderPass = fallbackPass;
				builder.SetRenderAttachment(resources.activeColorTexture, 0, AccessFlags.ReadWrite);
				builder.SetRenderFunc(static (BackgroundData pass, RasterGraphContext ctx) =>
					ctx.cmd.DrawProcedural(Matrix4x4.identity, pass.material, pass.shaderPass, MeshTopology.Triangles, 3, 1));
			}

			private void RecordBorders(RenderGraph graph, UniversalCameraData camera, UniversalRenderingData rendering,
				UniversalLightData lights, TextureHandle depth, bool stereo)
			{
				DrawingSettings drawing = RenderingUtils.CreateDrawingSettings(shaderTag, rendering, camera, lights,
					camera.defaultOpaqueSortFlags);
				drawing.perObjectData = PerObjectData.None;
				FilteringSettings filter = new(RenderQueueRange.opaque, LayerMask);
				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<PassData>("Scan borders", out PassData data);

				// The eye buffer and the offscreen depth texture can have opposite Y orientations.
				for (int eye = 0; eye < data.viewProjection.Length; eye++)
				{
					int view = stereo ? eye : 0;
					data.viewProjection[eye] = GL.GetGPUProjectionMatrix(camera.GetProjectionMatrix(view), true) *
					                           camera.GetViewMatrix(view);
				}

				data.surfaces = graph.CreateRendererList(new RendererListParams(rendering.cullResults, drawing, filter));
				builder.UseRendererList(data.surfaces);
				builder.SetRenderAttachmentDepth(depth, AccessFlags.Write);
				builder.AllowGlobalStateModification(true);
				builder.SetGlobalTextureAfterPass(depth, depthId);
				builder.SetRenderFunc(static (PassData pass, RasterGraphContext ctx) =>
				{
					ctx.cmd.SetGlobalMatrixArray(ViewProjectionId, pass.viewProjection);
					ctx.cmd.DrawRendererList(pass.surfaces);
				});
			}

			private void CopyEye(RenderGraph graph, TextureHandle depth, RenderTexture target, int eye)
			{
				if (!maskTargets.TryGetValue(target, out RTHandle handle))
				{
					handle = RTHandles.Alloc(target);
					maskTargets.Add(target, handle);
				}

				// OpenXR swapchain images can have the opposite origin to the offscreen scan.
				bool flip = SystemInfo.graphicsUVStartsAtTop &&
					(target.descriptor.flags & RenderTextureCreationFlags.AllowVerticalFlip) == 0;
				RenderGraphUtils.BlitMaterialParameters blit = new(depth, graph.ImportTexture(handle),
					flip ? new Vector2(1, -1) : Vector2.one, flip ? Vector2.up : Vector2.zero, preview, maskPass)
				{
					sourceSlice = eye,
					numSlices = 1
				};
				graph.AddBlitPass(blit, passName: "Scan mask");
			}

			public void ClearMask()
			{
				maskMissingSince = null;
				reportedMissingMask = false;
				SetMaskedOpacity(0);
				foreach (RTHandle handle in maskTargets.Values) handle.Release();
				maskTargets.Clear();
				PassthroughStylingFeature.ClearPassthroughMask();
			}
		}
	}
}
