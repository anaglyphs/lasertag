using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>Shows scanned surfaces while the local map editor is open.</summary>
	[RequireComponent(typeof(EnvMesher))]
	public sealed class ScanOverlay : MonoBehaviour
	{
		private static readonly int TintId = Shader.PropertyToID("_Tint");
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
			Color tint = material.GetColor(TintId);
			tint.a *= opacity;
			preview.SetColor(TintId, tint);

			if (visible == (opacity > 0)) return;
			visible = opacity > 0;
			mesher.SetChunkPreview(visible ? preview : null);
			if (visible)
			{
				borderPass ??= new ScanBorderPass();
				RenderPipelineManager.beginCameraRendering += EnqueueBorderPass;
			}
			else
				RenderPipelineManager.beginCameraRendering -= EnqueueBorderPass;
		}

		private void EnqueueBorderPass(ScriptableRenderContext context, Camera camera)
		{
			if (mesher.ChunksVisible || (camera.cullingMask & borderPass.LayerMask) == 0) return;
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
			private readonly ShaderTagId shaderTag = new("ScanBorderDepth");
			private readonly int depthId = Shader.PropertyToID("_ScanBorderDepth");
			public int LayerMask { get; } = UnityEngine.LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName);

			public ScanBorderPass()
			{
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
				TextureHandle depth = graph.CreateTexture(new TextureDesc(
					Mathf.Max(1, target.width / 2), Mathf.Max(1, target.height / 2))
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
				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<PassData>("Scan borders", out PassData data);

				// The eye buffer and the offscreen depth texture can have opposite Y orientations.
				bool stereo = camera.xr.enabled && camera.xr.singlePassEnabled;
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
		}
	}
}
