using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.XR.UILayers
{
	/// <summary>Routes a passive document into a layer texture without a camera or world-space input.</summary>
	internal sealed class DirectLayerPanel
	{
		private readonly UIDocument document;
		private readonly PanelSettings original;
		private readonly PanelSettings target;

		public DirectLayerPanel(UIDocument document, RenderTexture texture, float scale)
		{
			this.document = document;
			original = document.panelSettings;
			target = Object.Instantiate(original);
			target.name = texture.name;
			target.renderMode = PanelRenderMode.ScreenSpaceOverlay;
			target.targetTexture = texture;
			target.scaleMode = PanelScaleMode.ConstantPixelSize;
			target.scale = scale;
			target.clearColor = true;
			target.colorClearValue = Color.clear;
		}

		public bool SetAttached(bool attached)
		{
			PanelSettings current = document.panelSettings;
			if (current != original && current != target) return false;

			PanelSettings desired = attached ? target : original;
			if (current != desired) document.panelSettings = desired;
			return attached;
		}

		public void Destroy() => Object.Destroy(target);
	}
}
