using Anaglyph.XR;
using Anaglyph.XR.DepthKit;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR.ARFoundation;

namespace Anaglyph.LaserTag.Shaders
{
	/// <summary>
	/// Lights the depth map and composites its lit regions beneath virtual geometry.
	/// </summary>
	[DisallowMultipleRendererFeature("Depth Lighting")]
	public class DepthLightingRendererFeature : ScriptableRendererFeature
	{
		[SerializeField, Tooltip("Depth lighting shader. Requires Forward+ and Render Graph.")]
		private Shader shader;
		[SerializeField] private RenderingLayerMask renderingLayers = RenderingLayerMask.defaultRenderingLayerMask;
		[SerializeField, Min(1), Tooltip("Most point/spot lights evaluated per depth texel, in URP's visible-light order.")]
		private int maxLights = 32;

		private Material material;
		private IrradiancePass irradiancePass;
		private PassthroughAlphaPass passthroughAlphaPass;
		private CompositePass compositePass;
		private static bool globallyEnabled = true;

		public static void SetGloballyEnabled(bool value) => globallyEnabled = value;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => globallyEnabled = true;

		public override void Create()
		{
			irradiancePass?.Dispose();
			irradiancePass = null;
			passthroughAlphaPass = null;
			compositePass = null;
			CoreUtils.Destroy(material);
			material = shader != null ? CoreUtils.CreateEngineMaterial(shader) : null;
			if (material == null) return;

			// before the opaques, so drawing into the irradiance slices doesn't split the
			// eye buffer's native render pass
			irradiancePass = new IrradiancePass(material)
			{
				renderPassEvent = RenderPassEvent.BeforeRenderingOpaques
			};
			// after the camera image is drawn, before anything virtual covers it
			passthroughAlphaPass = new PassthroughAlphaPass(material)
			{
				renderPassEvent = RenderPassEvent.BeforeRenderingOpaques + 1
			};
			compositePass = new CompositePass(material)
			{
				// Transparent surfaces and scene tints blend over the light on the room.
				renderPassEvent = RenderPassEvent.BeforeRenderingTransparents
			};
		}

		public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
		{
			if (irradiancePass == null || !globallyEnabled || !DepthKitDriver.DepthAvailable) return;
			if (renderingData.cameraData.cameraType != CameraType.Game ||
			    renderingData.cameraData.renderType != CameraRenderType.Base ||
			    renderingData.cameraData.camera != MainXRRig.Camera) return;
			if (!AnyLightReachesEnvironment(renderingData.lightData)) return;
			bool stereo = renderingData.cameraData.xr.enabled && renderingData.cameraData.xr.singlePassEnabled;
			if (!DepthKitDriver.Instance.PrepareNormals(stereo)) return;

			irradiancePass.renderingLayers = renderingLayers.value;
			irradiancePass.maxLights = maxLights;
			renderer.EnqueuePass(irradiancePass);
			// a headset composites passthrough under a cleared eye buffer; a camera whose AR background
			// draws on a flat screen has the camera image in it opaque
			if (!renderingData.cameraData.xr.enabled &&
			    renderingData.cameraData.camera.TryGetComponent(out ARCameraBackground background) &&
			    background.backgroundRenderingEnabled)
				renderer.EnqueuePass(passthroughAlphaPass);
			renderer.EnqueuePass(compositePass);
		}

		// Clusters ignore rendering layers, so the shader still checks each light's layers.
		private bool AnyLightReachesEnvironment(LightData lights)
		{
			if (lights.additionalLightsCount == 0) return false;
			foreach (VisibleLight light in lights.visibleLights)
			{
				if (light.lightType is not (LightType.Point or LightType.Spot)) continue;
				if (!lights.supportsLightLayers || light.light == null ||
				    (light.light.GetUniversalAdditionalLightData().renderingLayers & renderingLayers.value) != 0) return true;
			}
			return false;
		}

		protected override void Dispose(bool disposing)
		{
			irradiancePass?.Dispose();
			irradiancePass = null;
			passthroughAlphaPass = null;
			compositePass = null;
			CoreUtils.Destroy(material);
			material = null;
		}

		private const int IrradianceShaderPass = 0;
		private const int CoverageShaderPass = 1;
		private const int CompositeShaderPass = 2;
		private const int PassthroughAlphaShaderPass = 3;

		private static readonly int IrradianceID = Shader.PropertyToID("_DepthLightIrradiance");
		private static readonly int CoverageID = Shader.PropertyToID("_DepthLightCoverage");
		private static readonly int GridID = Shader.PropertyToID("_DepthLightGrid");
		private static readonly int DepthClipToWorldID = Shader.PropertyToID("_DepthClipToWorld");

		// hands this camera's irradiance from IrradiancePass to CompositePass
		private sealed class DepthLightFrame : ContextItem
		{
			public TextureHandle irradiance;
			public TextureHandle coverage;
			public Vector4 grid;

			public override void Reset()
			{
				irradiance = TextureHandle.nullHandle;
				coverage = TextureHandle.nullHandle;
				grid = default;
			}
		}

		private sealed class IrradiancePass : ScriptableRenderPass
		{
			private static readonly int TexelSizeID = Shader.PropertyToID("_DepthLightTexelSize");
			private static readonly int WorldToCameraClipID = Shader.PropertyToID("_DepthLightWorldToCameraClip");
			private static readonly int MaxLightsID = Shader.PropertyToID("_DepthLightMaxLights");
			private static readonly int RenderingLayersID = Shader.PropertyToID("_EnvironmentRenderingLayers");

			private readonly Material material;
			private readonly MaterialPropertyBlock properties = new();
			private readonly GraphicsFormat format;
			private readonly MaterialPropertyBlock coverageProperties = new();
			private readonly ProfilingSampler coverageSampler = new("Depth Light Coverage");
			private readonly Matrix4x4[] depthClipToWorld = new Matrix4x4[2];
			private readonly Matrix4x4[] worldToCameraClip = new Matrix4x4[2];
			private RTHandle depthHandle;
			private RTHandle normalHandle;

			public uint renderingLayers;
			public int maxLights;

			public IrradiancePass(Material material)
			{
				this.material = material;
				profilingSampler = new ProfilingSampler("Depth Light Irradiance");
				format = SystemInfo.IsFormatSupported(GraphicsFormat.B10G11R11_UFloatPack32, GraphicsFormatUsage.Render)
					? GraphicsFormat.B10G11R11_UFloatPack32
					: GraphicsFormat.R16G16B16A16_SFloat;
			}

			private sealed class PassData
			{
				public Material material;
				public MaterialPropertyBlock properties;
				public Texture depth;
				public Texture normals;
				public Vector2 texelSize;
				public Matrix4x4[] worldToCameraClip;
				public int maxLights;
				public uint renderingLayers;
				public Matrix4x4[] depthClipToWorld;
			}

			public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
			{
				DepthKitDriver source = DepthKitDriver.Instance;
				if (source == null || source.DepthTex is not RenderTexture depth || source.NormTex == null) return;

				UpdateHandle(ref depthHandle, depth);
				UpdateHandle(ref normalHandle, source.NormTex);

				UniversalCameraData camera = frameData.Get<UniversalCameraData>();
				bool singlePassStereo = camera.xr.enabled && camera.xr.singlePassEnabled;
				for (int eye = 0; eye < 2; eye++)
				{
					depthClipToWorld[eye] = source.ViewInv[eye] * source.ProjInv[eye];
					// the unflipped matrices URP builds its clusters with
					int view = singlePassStereo ? eye : 0;
					worldToCameraClip[eye] = camera.GetProjectionMatrix(view) * camera.GetViewMatrix(view);
				}

				TextureHandle depthTexture = graph.ImportTexture(depthHandle);
				TextureHandle normalTexture = graph.ImportTexture(normalHandle);
				TextureHandle irradiance = graph.CreateTexture(new TextureDesc(depth.width, depth.height)
				{
					dimension = TextureDimension.Tex2DArray,
					slices = 2,
					format = format,
					filterMode = FilterMode.Bilinear,
					wrapMode = TextureWrapMode.Clamp,
					clearBuffer = false,
					vrUsage = singlePassStereo ? VRTextureUsage.TwoEyes : VRTextureUsage.None,
					name = "Depth Light Irradiance"
				});

				using (IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<PassData>(
					       "Depth Light Irradiance", out PassData data, profilingSampler))
				{
					data.material = material;
					data.properties = properties;
					data.depth = depth;
					data.normals = source.NormTex;
					data.texelSize = new Vector2(1f / depth.width, 1f / depth.height);
					data.worldToCameraClip = worldToCameraClip;
					data.maxLights = maxLights;
					data.renderingLayers = renderingLayers;
					data.depthClipToWorld = depthClipToWorld;

					builder.UseTexture(depthTexture, AccessFlags.Read);
					builder.UseTexture(normalTexture, AccessFlags.Read);
					// -1 binds every slice for single-pass stereo; without it only slice 0 is read
					builder.SetRenderAttachment(irradiance, 0, AccessFlags.WriteAll, 0, singlePassStereo ? -1 : 0);
					builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
					{
						data.properties.Clear();
						data.properties.SetTexture(DepthKitDriver.depthTexID, data.depth);
						data.properties.SetTexture(DepthKitDriver.normTexID, data.normals);
						data.properties.SetVector(TexelSizeID, data.texelSize);
						data.properties.SetMatrixArray(WorldToCameraClipID, data.worldToCameraClip);
						data.properties.SetFloat(MaxLightsID, data.maxLights);
						data.properties.SetInteger(RenderingLayersID, unchecked((int)data.renderingLayers));
						data.properties.SetMatrixArray(DepthClipToWorldID, data.depthClipToWorld);
						// one instance, doubled per eye by single-pass stereo
						context.cmd.DrawProcedural(Matrix4x4.identity, data.material, IrradianceShaderPass,
							MeshTopology.Triangles, 3, 1, data.properties);
					});
				}

				DepthLightFrame frame = frameData.GetOrCreate<DepthLightFrame>();
				frame.irradiance = irradiance;
				RecordCoverage(graph, frame, singlePassStereo);
			}

			private sealed class CoverageData
			{
				public Material material;
				public MaterialPropertyBlock properties;
				public TextureHandle irradiance;
				public Vector4 grid;
			}

			private void RecordCoverage(RenderGraph graph, DepthLightFrame frame, bool singlePassStereo)
			{
				// Each composite quad covers four 8x8 mask cells. Pad partial tiles at the texture edges.
				const int tileSize = 16;
				TextureDesc desc = frame.irradiance.GetDescriptor(graph);
				int columns = (desc.width + tileSize - 1) / tileSize;
				int rows = (desc.height + tileSize - 1) / tileSize;
				frame.grid = new Vector4(columns, rows, (float)tileSize / desc.width, (float)tileSize / desc.height);
				desc.width = columns * 2;
				desc.height = rows * 2;
				desc.format = GraphicsFormat.R8_UNorm;
				desc.name = "Depth Light Coverage";
				frame.coverage = graph.CreateTexture(desc);

				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<CoverageData>(
					"Depth Light Coverage", out CoverageData data, coverageSampler);
				data.material = material;
				data.properties = coverageProperties;
				data.irradiance = frame.irradiance;
				data.grid = frame.grid;
				builder.UseTexture(frame.irradiance, AccessFlags.Read);
				builder.SetRenderAttachment(frame.coverage, 0, AccessFlags.WriteAll, 0, singlePassStereo ? -1 : 0);
				builder.SetRenderFunc(static (CoverageData data, RasterGraphContext context) =>
				{
					data.properties.Clear();
					data.properties.SetTexture(IrradianceID, (RTHandle)data.irradiance);
					data.properties.SetVector(GridID, data.grid);
					context.cmd.DrawProcedural(Matrix4x4.identity, data.material, CoverageShaderPass,
						MeshTopology.Triangles, 3, 1, data.properties);
				});
			}

			private static void UpdateHandle(ref RTHandle handle, RenderTexture texture)
			{
				if (handle != null && handle.rt == texture) return;
				handle?.Release();
				handle = RTHandles.Alloc(texture);
			}

			public void Dispose()
			{
				depthHandle?.Release();
				normalHandle?.Release();
				depthHandle = null;
				normalHandle = null;
			}
		}

		// zeroes the eye buffer's alpha so the composite reads the camera image drawn into it as
		// passthrough; virtual objects drawn afterwards write their own coverage
		private sealed class PassthroughAlphaPass : ScriptableRenderPass
		{
			private readonly Material material;

			public PassthroughAlphaPass(Material material)
			{
				this.material = material;
				profilingSampler = new ProfilingSampler("Depth Light Passthrough Alpha");
			}

			private sealed class PassData
			{
				public Material material;
			}

			public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
			{
				if (!frameData.Contains<DepthLightFrame>() || !frameData.Get<DepthLightFrame>().irradiance.IsValid()) return;

				UniversalResourceData resources = frameData.Get<UniversalResourceData>();
				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<PassData>(
					"Depth Light Passthrough Alpha", out PassData data, profilingSampler);

				data.material = material;
				builder.SetRenderAttachment(resources.activeColorTexture, 0, AccessFlags.ReadWrite);
				// matching the opaque pass's attachments keeps this merged into its native render pass
				builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.ReadWrite);
				builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
					context.cmd.DrawProcedural(Matrix4x4.identity, data.material, PassthroughAlphaShaderPass,
						MeshTopology.Triangles, 3, 1));
			}
		}

		private sealed class CompositePass : ScriptableRenderPass
		{
			private readonly Material material;
			private readonly MaterialPropertyBlock properties = new();

			public CompositePass(Material material)
			{
				this.material = material;
				profilingSampler = new ProfilingSampler("Depth Lighting");
			}

			private sealed class PassData
			{
				public Material material;
				public MaterialPropertyBlock properties;
				public TextureHandle irradiance;
				public TextureHandle coverage;
				public Vector4 grid;
				public int vertexCount;
			}

			public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
			{
				if (!frameData.Contains<DepthLightFrame>()) return;
				DepthLightFrame frame = frameData.Get<DepthLightFrame>();
				if (!frame.irradiance.IsValid()) return;

				UniversalResourceData resources = frameData.Get<UniversalResourceData>();
				UniversalCameraData camera = frameData.Get<UniversalCameraData>();

				using IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass<PassData>(
					"Depth Lighting", out PassData data, profilingSampler);

				data.material = material;
				data.properties = properties;
				data.irradiance = frame.irradiance;
				data.coverage = frame.coverage;
				data.grid = frame.grid;
				data.vertexCount = (int)frame.grid.x * (int)frame.grid.y * 6;

				builder.UseTexture(frame.irradiance, AccessFlags.Read);
				builder.UseTexture(frame.coverage, AccessFlags.Read);
				builder.SetRenderAttachment(resources.activeColorTexture, 0, AccessFlags.ReadWrite);
				// unused, but matching the transparent pass's attachments keeps this merged
				// into its native render pass
				builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.ReadWrite);
				if (camera.xr.enabled)
				{
					bool canFoveateIntermediate = true;
#if UNITY_ANDROID || UNITY_WSA
					canFoveateIntermediate = Application.isEditor || XRSystem.GetRenderViewportScale() == 1.0f;
#endif
					builder.EnableFoveatedRasterization(camera.xr.supportsFoveatedRendering &&
					                                   (canFoveateIntermediate || resources.isActiveTargetBackBuffer));
					builder.SetExtendedFeatureFlags(ExtendedFeatureFlags.MultiviewRenderRegionsCompatible);
				}
				builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
				{
					data.properties.Clear();
					data.properties.SetTexture(IrradianceID, (RTHandle)data.irradiance);
					data.properties.SetTexture(CoverageID, (RTHandle)data.coverage);
					data.properties.SetVector(GridID, data.grid);
					context.cmd.DrawProcedural(Matrix4x4.identity, data.material, CompositeShaderPass,
						MeshTopology.Triangles, data.vertexCount, 1, data.properties);
				});
			}
		}
	}
}
