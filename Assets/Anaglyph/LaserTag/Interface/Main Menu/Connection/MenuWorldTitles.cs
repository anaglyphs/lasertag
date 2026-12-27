using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Positions the visible page headings in the scene behind the interactive menu.</summary>
	internal sealed class MenuWorldTitles : IDisposable
	{
		private const string SourceClass = "world-title-source";
		private readonly UIDocument menu;
		private readonly Vector2 panelSize;
		private readonly Dictionary<Label, Heading> headings = new();
		private float depth;
		private (Label source, Vector2 center, float scale, float amount, Color color, float opacity) motion;

		/// <summary>Each page keeps its own transform so two headings can move and fade independently.</summary>
		private sealed class Heading
		{
			public readonly Label source;
			public UIDocument document;
			public Label text;

			private readonly VisualElement page;
			private (string text, float width, float size, FontDefinition font) measured;
			private float fit = 1;

			public Heading(Label source)
			{
				this.source = source;
				page = source.parent;
				while (page.parent != null && !page.ClassListContains("main-menu"))
					page = page.parent;
			}

			public float FitToPage()
			{
				IResolvedStyle style = source.resolvedStyle;
				float width = page.contentRect.width;
				if (!(width > 0)) return fit;
				if (style.position != Position.Absolute)
				{
					ResetFit();
					return fit;
				}

				if (measured.Equals((source.text, width, style.fontSize, style.unityFontDefinition))) return fit;
				float naturalWidth = source.MeasureTextSize(source.text, 0, VisualElement.MeasureMode.Undefined,
					0, VisualElement.MeasureMode.Undefined).x;
				if (!(naturalWidth > 0)) return fit;

				measured = (source.text, width, style.fontSize, style.unityFontDefinition);
				fit = Mathf.Min(1, 2 * width / naturalWidth);
				source.style.scale = new Scale(new Vector3(fit, fit, 1));
				return fit;
			}

			public void ResetFit()
			{
				if (measured.width == 0) return;
				measured = default;
				fit = 1;
				source.style.scale = StyleKeyword.Null;
			}
		}

		public MenuWorldTitles(UIDocument menu, Vector2 panelSize)
		{
			this.menu = menu;
			this.panelSize = panelSize;
			menu.rootVisualElement.Query<Label>(className: "menu-word").ForEach(label => headings.Add(label, new Heading(label)));
		}

		public bool Enabled => depth > 0;

		public float FontSize(Label source) => source.resolvedStyle.fontSize * headings[source].FitToPage();

		public void Dispose()
		{
			depth = 0;
			foreach (Heading heading in headings.Values)
			{
				heading.ResetFit();
				heading.source.RemoveFromClassList(SourceClass);
				if (heading.document != null) UnityEngine.Object.Destroy(heading.document.gameObject);
			}
		}

		public void Move(Label source, VisualElement parent, Vector2 position, float scale, float amount, Color color, float opacity)
		{
			Vector2 center = parent.ChangeCoordinatesTo(menu.rootVisualElement, position);
			motion = (source, center, scale, amount, color, opacity);
			Update(depth);
		}

		public void EndMotion() => motion = default;

		public void Update(float depth)
		{
			this.depth = depth;
			VisualElement root = menu.rootVisualElement;
			bool visible = Enabled && root.resolvedStyle.display != DisplayStyle.None;
			foreach (Heading heading in headings.Values)
			{
				Label source = heading.source;
				float fit = source.layout.width > 0 ? heading.FitToPage() : 1;
				bool moving = motion.source == source;
				float opacity = visible ? HeadingOpacity(source, moving) : 0;
				if (opacity <= 0)
				{
					if (heading.document != null && source.ClassListContains(SourceClass))
					{
						source.RemoveFromClassList(SourceClass);
						heading.document.rootVisualElement.style.display = DisplayStyle.None;
					}
					continue;
				}

				if (heading.document == null) CreateDocument(heading);
				if (!source.ClassListContains(SourceClass))
				{
					source.AddToClassList(SourceClass);
					heading.document.rootVisualElement.style.display = DisplayStyle.Flex;
					heading.text.style.unityFontDefinition = source.resolvedStyle.unityFontDefinition;
					heading.text.style.fontSize = source.resolvedStyle.fontSize;
				}

				heading.text.text = source.text;
				heading.text.style.color = moving ? motion.color : source.resolvedStyle.color;
				heading.text.style.opacity = opacity;

				Vector2 center = moving ? motion.center : source.ChangeCoordinatesTo(root, source.contentRect.center);
				center -= root.contentRect.center;
				Vector2 unitsPerPixel = panelSize / root.layout.size;
				Transform front = menu.transform;
				Vector3 position = front.TransformPoint(center.x * unitsPerPixel.x, -center.y * unitsPerPixel.y, 0);
				float distance = moving ? depth * motion.amount : depth;
				Transform rear = heading.document.transform;
				rear.SetPositionAndRotation(position + front.forward * distance, front.rotation);
				rear.localScale = front.localScale * fit * (moving ? motion.scale : 1);
			}
		}

		private float HeadingOpacity(Label source, bool moving)
		{
			if (!(source.layout.width > 0) || source.resolvedStyle.display == DisplayStyle.None) return 0;
			if (!moving && source.style.visibility.value == Visibility.Hidden) return 0;

			// The moving word has its own fade. Other titles follow their page, including the outgoing one.
			float opacity = moving ? motion.opacity : source.resolvedStyle.opacity;
			for (VisualElement element = source.parent; element != null; element = element.parent)
			{
				if (element.resolvedStyle.display == DisplayStyle.None) return 0;
				if (!moving) opacity *= element.resolvedStyle.opacity;
			}
			return opacity;
		}

		private void CreateDocument(Heading heading)
		{
			// A sibling is independent of the main document's XR capture and input surface.
			GameObject panel = new("Menu title", typeof(RectTransform));
			panel.SetActive(false);
			panel.transform.SetParent(menu.transform.parent, false);
			panel.layer = LayerMask.NameToLayer("UI");
			UIDocument document = panel.AddComponent<UIDocument>();
			document.panelSettings = menu.panelSettings;
			document.worldSpaceSizeMode = WorldSpaceSizeMode.Dynamic;
			document.pivot = Pivot.Center;
			panel.SetActive(true);
			document.rootVisualElement.style.unityMaterial = menu.rootVisualElement.style.unityMaterial;
			document.rootVisualElement.pickingMode = PickingMode.Ignore;
			Label text = new() { pickingMode = PickingMode.Ignore };
			text.style.marginLeft = text.style.marginRight = 0;
			text.style.marginTop = text.style.marginBottom = 0;
			text.style.paddingLeft = text.style.paddingRight = 0;
			text.style.paddingTop = text.style.paddingBottom = 0;
			text.style.unityTextAlign = TextAnchor.MiddleCenter;
			text.style.whiteSpace = WhiteSpace.NoWrap;
			text.style.overflow = Overflow.Visible;
			document.rootVisualElement.Add(text);
			heading.document = document;
			heading.text = text;
		}
	}
}
