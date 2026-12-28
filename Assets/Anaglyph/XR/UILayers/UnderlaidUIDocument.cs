using System.Collections.Generic;
using Unity.XR.CompositionLayers;
using Unity.XR.CompositionLayers.Extensions;
using Unity.XR.CompositionLayers.Layers;
using Unity.XR.CompositionLayers.Services;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UIElements;
using UnityEngine.XR.OpenXR.CompositionLayers;

namespace Anaglyph.XR.UILayers
{
	/// <summary>
	/// Displays a document on an XR quad, preserving world-space input when using a mirror camera.
	/// Transparent overlays blend above the scene. Depth-tested underlays use a hole in the eye buffer.
	/// </summary>
	[RequireComponent(typeof(UIDocument))]
	public class UnderlaidUIDocument : MonoBehaviour
	{
		private const float MirrorCameraDistance = 0.05f;

		[SerializeField, Tooltip("Render directly to the quad texture for documents without world-space input.")]
		private bool renderDirectly;

		[SerializeField, Tooltip("Unity layer that the main camera does not render.")]
		private string mirroredUnityLayerName = "Composited UI";

		[SerializeField] private Shader holeShader;

		[SerializeField, Tooltip("Show the panel over all scene content, instead of behind nearer content.")]
		private bool drawOverScene = true;

		[SerializeField, Tooltip("Where documents on the same side of the scene overlap, the one with the higher priority shows in front.")]
		private int drawPriority;

		[SerializeField, Tooltip("URP renderer index for the mirror camera: one without features, rendering the mirrored Unity layer.")]
		private int mirrorCameraRendererIndex = 1;

		[SerializeField, Range(0.001f, MirrorCameraDistance * 0.5f)]
		[Tooltip("Depth captured on each side of the document. Keep this below the distance to nearby panels.")]
		private float mirrorHalfDepthInMeters = 0.005f;

		[SerializeField, Tooltip("Must match the world-space PanelSettings' Pixels Per Unit.")]
		private float panelPixelsPerUnit = 100;

		[SerializeField, Tooltip("Layer texture pixels per panel pixel.")]
		private float textureScale = 1.5f;

		private UIDocument document;
		private int displayedUnityLayer;
		private int mirroredUnityLayer;

		private GameObject layerRoot;
		private CompositionLayer compositionLayer;
		private Camera mirrorCamera;
		private DirectLayerPanel panel;
		private RenderTexture layerTexture;
		private Material holeMaterial;

		private const int HighestScratchOrder = -1000;
		private static readonly List<UnderlaidUIDocument> documentsShowingLayers = new();

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => documentsShowingLayers.Clear();

		/// <summary>Where documents on the same side of the scene overlap, the one with the higher priority shows in front.</summary>
		public int DrawPriority
		{
			get => drawPriority;
			set
			{
				if (drawPriority == value) return;
				drawPriority = value;
				OrderLayersByDrawPriority();
			}
		}

		private bool IsDocumentDisplayed
		{
			get
			{
				VisualElement root = document.rootVisualElement;
				return root != null && root.resolvedStyle.display != DisplayStyle.None;
			}
		}

		private bool IsViewedFromFront
		{
			get
			{
				Camera viewer = Camera.main;
				return viewer == null ||
					Vector3.Dot(viewer.transform.position - transform.position, transform.forward) < 0;
			}
		}

		private void Awake()
		{
			document = GetComponent<UIDocument>();
			displayedUnityLayer = gameObject.layer;
			mirroredUnityLayer = LayerMask.NameToLayer(mirroredUnityLayerName);

			if (!renderDirectly && mirroredUnityLayer < 0)
				Debug.LogError($"{name}: Unity layer '{mirroredUnityLayerName}' does not exist.", this);

			if (document.worldSpaceSizeMode != WorldSpaceSizeMode.Fixed)
				Debug.LogWarning($"{name}: {nameof(UnderlaidUIDocument)} expects a fixed-size document.", this);
		}

		private void OnDisable()
		{
			panel?.SetAttached(false);
			gameObject.layer = displayedUnityLayer;
			if (layerRoot != null) layerRoot.SetActive(false);
			documentsShowingLayers.Remove(this);
		}

		private void OnDestroy()
		{
			panel?.Destroy();
			if (layerRoot != null) Destroy(layerRoot);
			Destroy(holeMaterial);

			if (layerTexture != null)
				layerTexture.Release();

			Destroy(layerTexture);
		}

		private void LateUpdate()
		{
			bool composited = (renderDirectly || mirroredUnityLayer >= 0) && OpenXRLayerProvider.isStarted;
			if (!renderDirectly)
			{
				int layer = composited ? mirroredUnityLayer : displayedUnityLayer;
				if (gameObject.layer != layer) gameObject.layer = layer;
			}

			bool displayed = composited && document.isActiveAndEnabled && IsDocumentDisplayed;
			bool showLayer = displayed && IsViewedFromFront;

			if (showLayer && layerRoot == null)
			{
				if (renderDirectly && document.panelSettings.renderMode != PanelRenderMode.WorldSpace) return;
				CreateLayer();
			}

			if (layerRoot == null)
				return;

			if (panel != null && !panel.SetAttached(displayed)) showLayer = false;

			if (layerRoot.activeSelf != showLayer)
			{
				layerRoot.SetActive(showLayer);
				documentsShowingLayers.Remove(this);
				if (showLayer) documentsShowingLayers.Add(this);
				OrderLayersByDrawPriority();
			}

			if (!showLayer)
				return;

			if (!renderDirectly) PlaceMirrorCamera();
			if (!drawOverScene) KeepPassthroughBehindUnderlays();
		}

		private Vector2 PanelSizeInUnits => document.worldSpaceSize / panelPixelsPerUnit;

		private Vector2 PanelCenterFromPivot
		{
			get
			{
				Vector2 half = PanelSizeInUnits * 0.5f;
				return document.pivot switch
				{
					Pivot.TopLeft => new Vector2(half.x, -half.y),
					Pivot.TopCenter => new Vector2(0, -half.y),
					Pivot.TopRight => new Vector2(-half.x, -half.y),
					Pivot.LeftCenter => new Vector2(half.x, 0),
					Pivot.RightCenter => new Vector2(-half.x, 0),
					Pivot.BottomLeft => new Vector2(half.x, half.y),
					Pivot.BottomCenter => new Vector2(0, half.y),
					Pivot.BottomRight => new Vector2(-half.x, half.y),
					_ => Vector2.zero,
				};
			}
		}

		private void CreateLayer()
		{
			Vector2 panelSize = PanelSizeInUnits;

			layerTexture = new RenderTexture(
				Mathf.CeilToInt(document.worldSpaceSize.x * textureScale),
				Mathf.CeilToInt(document.worldSpaceSize.y * textureScale),
				renderDirectly ? 0 : 16, RenderTextureFormat.ARGB32)
			{
				name = $"{name} UI Layer",
			};
			layerTexture.Create();

			// built inactive so the layer registers only once fully configured
			layerRoot = new GameObject(layerTexture.name);
			layerRoot.SetActive(false);
			layerRoot.transform.SetParent(transform, false);
			layerRoot.transform.localPosition = PanelCenterFromPivot;

			var layerData = new QuadLayerData
			{
				Size = panelSize,
				ApplyTransformScale = true,
				BlendType = BlendType.Premultiply,
			};
			compositionLayer = layerRoot.AddComponent<CompositionLayer>();
			compositionLayer.ChangeLayerDataType(layerData);

			var textures = layerRoot.AddComponent<TexturesExtension>();
			textures.sourceTexture = TexturesExtension.SourceTextureEnum.LocalTexture;
			textures.LeftTexture = layerTexture;

			if (!drawOverScene) CreateHole(panelSize);
			if (renderDirectly)
				panel = new DirectLayerPanel(document, layerTexture, textureScale);
			else
				CreateMirrorCamera();

			layerRoot.SetActive(true);
			documentsShowingLayers.Add(this);
			OrderLayersByDrawPriority();
		}

		// Move to unused slots before reordering. A layer cannot claim another live layer's order.
		private static void OrderLayersByDrawPriority()
		{
			documentsShowingLayers.Sort((a, b) => a.drawPriority.CompareTo(b.drawPriority));
			foreach (UnderlaidUIDocument document in documentsShowingLayers)
				document.compositionLayer.Order = CompositionLayerManager.GetNextUnusedLayer(HighestScratchOrder);

			int overlayOrder = 1;
			foreach (UnderlaidUIDocument document in documentsShowingLayers)
			{
				if (!document.drawOverScene) continue;
				overlayOrder = CompositionLayerManager.GetNextUnusedLayer(overlayOrder);
				document.compositionLayer.Order = overlayOrder++;
			}

			int underlayOrder = -1;
			for (int i = documentsShowingLayers.Count - 1; i >= 0; i--)
			{
				UnderlaidUIDocument document = documentsShowingLayers[i];
				if (document.drawOverScene) continue;
				underlayOrder = CompositionLayerManager.GetNextUnusedLayer(underlayOrder);
				document.compositionLayer.Order = underlayOrder--;
			}
		}

		private void CreateHole(Vector2 panelSize)
		{
			holeMaterial = new Material(holeShader) { name = $"{name} Hole" };

			var hole = new GameObject("Hole");
			hole.layer = displayedUnityLayer;
			hole.transform.SetParent(layerRoot.transform, false);
			hole.transform.localScale = new Vector3(panelSize.x, panelSize.y, 1);

			hole.AddComponent<MeshFilter>().sharedMesh = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
			var holeRenderer = hole.AddComponent<MeshRenderer>();
			holeRenderer.sharedMaterial = holeMaterial;
			holeRenderer.shadowCastingMode = ShadowCastingMode.Off;
			holeRenderer.receiveShadows = false;
		}

		private void CreateMirrorCamera()
		{
			var cameraObject = new GameObject("Mirror Camera");
			cameraObject.transform.SetParent(layerRoot.transform, false);

			mirrorCamera = cameraObject.AddComponent<Camera>();
			mirrorCamera.orthographic = true;
			mirrorCamera.cullingMask = 1 << mirroredUnityLayer;
			mirrorCamera.clearFlags = CameraClearFlags.SolidColor;
			mirrorCamera.backgroundColor = Color.clear;
			mirrorCamera.targetTexture = layerTexture;
			mirrorCamera.allowHDR = false;
			mirrorCamera.allowMSAA = false;
			mirrorCamera.useOcclusionCulling = false;
			mirrorCamera.nearClipPlane = MirrorCameraDistance - mirrorHalfDepthInMeters;
			mirrorCamera.farClipPlane = MirrorCameraDistance + mirrorHalfDepthInMeters;

			var urpCamera = mirrorCamera.GetUniversalAdditionalCameraData();
			urpCamera.SetRenderer(mirrorCameraRendererIndex);
			urpCamera.allowXRRendering = false;
			urpCamera.renderPostProcessing = false;
			urpCamera.antialiasing = AntialiasingMode.None;
			urpCamera.requiresDepthTexture = false;
			urpCamera.requiresColorTexture = false;
			urpCamera.renderShadows = false;
		}

		// camera view ignores transform scale, so its pose and size are set in world units
		private void PlaceMirrorCamera()
		{
			Transform layerTransform = layerRoot.transform;
			float worldHeight = PanelSizeInUnits.y * layerTransform.lossyScale.y;

			mirrorCamera.transform.SetPositionAndRotation(
				layerTransform.position - layerTransform.forward * MirrorCameraDistance,
				layerTransform.rotation);
			mirrorCamera.orthographicSize = worldHeight * 0.5f;
			mirrorCamera.aspect = (float)layerTexture.width / layerTexture.height;
		}

		private static void KeepPassthroughBehindUnderlays()
		{
			var passthroughType = CompositionLayerManager.PassthroughLayerType;
			var layers = CompositionLayerManager.Instance?.CompositionLayers;

			if (passthroughType == null || layers == null)
				return;

			CompositionLayer passthrough = null;
			int lowestOtherOrder = 0;

			foreach (CompositionLayer layer in layers)
			{
				if (layer == null || layer.LayerData == null)
					continue;

				if (passthroughType.IsInstanceOfType(layer.LayerData))
					passthrough = layer;
				else
					lowestOtherOrder = Mathf.Min(lowestOtherOrder, layer.Order);
			}

			if (passthrough != null && lowestOtherOrder < 0 && passthrough.Order > lowestOtherOrder)
				passthrough.Order = CompositionLayerManager.GetNextUnusedLayer(lowestOtherOrder);
		}
	}
}
