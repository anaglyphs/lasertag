using Unity.XR.CompositionLayers;
using Unity.XR.CompositionLayers.Extensions;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.XR.UILayers
{
	/// <summary>
	/// Shows a fixed-size, center-pivoted world-space UIDocument on a head-locked
	/// composition layer while <see cref="HeadLockedLayersFeature"/> is available,
	/// and as ordinary world-space UI otherwise. The layer takes the document's
	/// place: same pose, same physical size.
	/// </summary>
	[RequireComponent(typeof(UIDocument))]
	public class HeadLockedUIDocument : MonoBehaviour
	{
		[SerializeField, Tooltip("Must match the world-space PanelSettings' Pixels Per Unit.")]
		private float panelPixelsPerUnit = 100;

		[SerializeField, Tooltip("Layer texture pixels per panel pixel.")]
		private float textureScale = 1.5f;

		[SerializeField] private CompositionLayer layerPrefab;

		private UIDocument document;
		private DirectLayerPanel panel;
		private RenderTexture layerTexture;
		private GameObject layerObject;

		public bool HasContent { get; set; } = true;

		private void Awake()
		{
			document = GetComponent<UIDocument>();

			if (document.worldSpaceSizeMode != WorldSpaceSizeMode.Fixed || document.pivot != Pivot.Center)
				Debug.LogWarning($"{name}: {nameof(HeadLockedUIDocument)} expects a fixed-size, " +
				                 "center-pivoted document; the layer will not match it.", this);
		}

		private void LateUpdate() => ShowOnLayer(HeadLockedLayersFeature.IsAvailable);

		private void OnDisable() => ShowOnLayer(false);

		private void OnDestroy()
		{
			panel?.Destroy();
			if (layerObject != null) Destroy(layerObject);

			if (layerTexture != null)
				layerTexture.Release();

			Destroy(layerTexture);
		}

		private void ShowOnLayer(bool onLayer)
		{
			if (layerObject == null)
			{
				if (!onLayer || !HasContent || !document.isActiveAndEnabled || document.panelSettings.renderMode != PanelRenderMode.WorldSpace) return;
				CreateLayer();
			}

			bool visible = panel.SetAttached(onLayer && HasContent && document.isActiveAndEnabled);
			if (layerObject.activeSelf != visible)
				layerObject.SetActive(visible);
		}

		private void CreateLayer()
		{
			Vector2 panelSize = document.worldSpaceSize;

			layerTexture = new RenderTexture(
				Mathf.CeilToInt(panelSize.x * textureScale),
				Mathf.CeilToInt(panelSize.y * textureScale),
				0, RenderTextureFormat.ARGB32)
			{
				name = $"{name} Head-Locked Layer",
			};
			layerTexture.Create();

			panel = new DirectLayerPanel(document, layerTexture, textureScale);

			// The prefab stays inactive until the layer has its size and texture.
			CompositionLayer layer = Instantiate(layerPrefab, transform, false);
			layerObject = layer.gameObject;
			((HeadLockedQuadLayerData)layer.LayerData).Size = panelSize / panelPixelsPerUnit;
			layer.GetComponent<TexturesExtension>().LeftTexture = layerTexture;
		}
	}
}
