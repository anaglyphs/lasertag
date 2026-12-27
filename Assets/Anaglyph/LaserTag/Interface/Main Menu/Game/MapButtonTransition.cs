using Anaglyph.Menu;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Moves the Map action between the match grid and the palette on the panel's existing flight.</summary>
	internal sealed class MapButtonTransition
	{
		private readonly VisualElement root;
		private readonly NavPage session;
		private readonly Button open;
		private readonly VisualElement palette;
		private readonly Button back;
		private readonly Label heading;
		private readonly VisualElement shade;
		private readonly VisualElement tools;
		private readonly VisualElement header;
		private readonly Button start;
		private readonly VisualElement sessionActions;
		private readonly VisualElement grid;
		private VisualElement coordinates;
		private VisualElement moving;
		private NavPage outgoing;
		private Button outgoingButton;
		private StyleEnum<DisplayStyle> backDisplay;
		private Button arrow;
		private Color arrowTint;
		private Vector2 origin;
		private float originFontSize;
		private float progress;

		public MapButtonTransition(VisualElement root, NavPage session)
		{
			this.root = root;
			this.session = session;
			open = Require<Button>(session, "setup-map-button");
			palette = Require<VisualElement>(session, "match-palette");
			back = Require<Button>(palette, "map-back-button");
			heading = Require<Label>(back, "map-heading");
			shade = Require<VisualElement>(session, "palette-shade");
			tools = Require<VisualElement>(session, "palette-tools");
			grid = Require<VisualElement>(session, "match-grid");
			header = Require<VisualElement>(open.GetFirstAncestorOfType<NavPage>(), "match-header");
			start = Require<Button>(session, "start-button");
			sessionActions = Require<VisualElement>(open.GetFirstAncestorOfType<NavPage>(), "session-actions");
		}

		private float FontSize(VisualElement element) => element == palette ? heading.resolvedStyle.fontSize : open.resolvedStyle.fontSize;

		// The palette travels as a unit, pivoting about the first letter of Map.
		private Vector2 TextAnchor(VisualElement element) => element == palette
			? heading.ChangeCoordinatesTo(palette, new Vector2(0, heading.layout.height * 0.5f))
			: new Vector2(open.contentRect.x, open.contentRect.center.y);

		public void Begin(bool toHand, bool onScreen)
		{
			VisualElement source = toHand ? open : palette;
			if (!(source.layout.width > 0) || root.panel == null)
			{
				Finish();
				return;
			}
			// The phone moves its document to the dock. XR moves the entire document through space.
			coordinates = onScreen ? root.panel.visualTree : root;
			origin = source.ChangeCoordinatesTo(coordinates, TextAnchor(source));
			originFontSize = FontSize(source) * source.resolvedStyle.scale.value.x;
			Finish();
			if (!session.enabledSelf) return;
			moving = toHand ? palette : open;
			arrow = toHand ? back : open;
			arrowTint = arrow.resolvedStyle.unityBackgroundImageTintColor;
			session.SetEnabled(false);
			if (!onScreen)
			{
				// Both XR pages share a fixed frame. The phone resizes its document when docking.
				outgoing = source.GetFirstAncestorOfType<NavPage>();
				outgoingButton = toHand ? open : back;
				outgoingButton.style.opacity = 0;
				// Back loses its history entry immediately. Keep its row until the tools fade out.
				backDisplay = back.style.display;
				if (!toHand) back.style.display = DisplayStyle.Flex;
				outgoing.AddToClassList("map-fade-out");
				outgoing.style.display = DisplayStyle.Flex;
			}
			progress = 0;
			moving.RegisterCallback<GeometryChangedEvent>(HandleButtonLayout);
			if (toHand) heading.RegisterCallback<GeometryChangedEvent>(HandleButtonLayout);
			// The phone can dock the whole document after laying out the destination button in the same frame.
			if (onScreen) root.RegisterCallback<GeometryChangedEvent>(HandleButtonLayout);
			moving.style.opacity = 0;
			SetReveal(0);
		}

		private void HandleButtonLayout(GeometryChangedEvent _) => Advance(progress);

		public void Advance(float elapsed)
		{
			progress = elapsed;
			if (moving == null || !(moving.layout.width > 0)) return;
			Vector2 anchor = TextAnchor(moving);
			float fontSize = FontSize(moving);
			if (!(fontSize > 0) || moving == palette && !(heading.layout.height > 0)) return;
			bool opening = moving == palette;
			float travel = opening ? progress : Mathf.InverseLerp(0.12f, 0.8f, progress);
			float remaining = 1 - Mathf.SmoothStep(0, 1, travel);
			Vector2 offset = (coordinates.ChangeCoordinatesTo(moving.parent, origin) - moving.layout.position - anchor) * remaining;
			float scale = Mathf.Lerp(1, originFontSize / fontSize, remaining);
			moving.style.transformOrigin = new TransformOrigin(anchor.x, anchor.y);
			moving.style.scale = new Scale(new Vector3(scale, scale, 1));
			moving.style.translate = new Translate(offset.x, offset.y);
			moving.style.opacity = StyleKeyword.Null;
			bool flyingToHand = opening && outgoing != null;
			if (outgoing != null)
			{
				// Map crosses Play before it reaches the grid.
				if (opening) start.style.opacity = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(0, 0.16f, progress));
				float fadeEnd = opening ? 0.44f : 0.22f;
				outgoing.style.opacity = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(0, fadeEnd, progress));
			}
			float revealProgress = !opening ? Mathf.InverseLerp(0.68f, 1, progress)
				: flyingToHand ? Mathf.InverseLerp(0.19f, 0.62f, progress)
				: Mathf.InverseLerp(0.28f, 0.78f, progress);
			SetReveal(Mathf.SmoothStep(0, 1, revealProgress));
		}

		private void SetReveal(float reveal)
		{
			Color tint = arrowTint;
			tint.a *= reveal;
			arrow.style.unityBackgroundImageTintColor = tint;
			if (moving == palette)
				shade.style.opacity = tools.style.opacity = reveal;
			else
				grid.style.opacity = start.style.opacity = sessionActions.style.opacity = header.style.opacity = reveal;
		}

		public void Finish()
		{
			if (moving == null) return;
			if (outgoing != null)
			{
				if (outgoing.ParentView?.CurrentPage != outgoing)
				{
					outgoing.style.display = DisplayStyle.None;
					if (outgoingButton == back) back.style.display = backDisplay;
				}
				outgoing.RemoveFromClassList("map-fade-out");
				outgoing.style.opacity = outgoingButton.style.opacity = StyleKeyword.Null;
				outgoing = null;
			}
			moving.UnregisterCallback<GeometryChangedEvent>(HandleButtonLayout);
			heading.UnregisterCallback<GeometryChangedEvent>(HandleButtonLayout);
			root.UnregisterCallback<GeometryChangedEvent>(HandleButtonLayout);
			moving.style.translate = StyleKeyword.Null;
			moving.style.transformOrigin = StyleKeyword.Null;
			moving.style.scale = StyleKeyword.Null;
			moving.style.opacity = StyleKeyword.Null;
			arrow.style.unityBackgroundImageTintColor = StyleKeyword.Null;
			shade.style.opacity = tools.style.opacity = StyleKeyword.Null;
			grid.style.opacity = start.style.opacity = sessionActions.style.opacity = header.style.opacity = StyleKeyword.Null;
			session.SetEnabled(true);
			moving = null;
		}
	}
}
