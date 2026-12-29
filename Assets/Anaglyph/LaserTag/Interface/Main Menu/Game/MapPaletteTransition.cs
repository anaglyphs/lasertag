using Anaglyph.Menu;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Crossfades the two pages while the document travels to or from the hand.</summary>
	internal sealed class MapPaletteTransition
	{
		private readonly NavView gameNavigation;
		private readonly NavView navigation;
		private readonly NavPage match;
		private readonly NavPage palette;
		private readonly Button back;
		private NavPage outgoing;
		private Rect phoneBounds;
		private float startOpacity;
		private float elapsed;

		public MapPaletteTransition(NavView gameNavigation, NavView navigation)
		{
			this.gameNavigation = gameNavigation;
			this.navigation = navigation;
			match = navigation.GetPage(navigation.FirstPageName);
			palette = navigation.GetPage(MatchObjectsBinder.PageName);
			back = Require<Button>(palette, "map-back-button");
		}

		public void Begin(NavPage next, bool onScreen)
		{
			bool opening = next == palette;
			NavPage previous = opening ? match : palette;
			startOpacity = outgoing != null ? palette.style.opacity.value : opening ? 0 : 1;
			Finish();
			if ((!opening && next != match) || !gameNavigation.enabledInHierarchy || !(previous.layout.width > 0)) return;

			outgoing = previous;
			gameNavigation.SetInputSuspended(true);
			// Navigation hides Back as soon as the history entry is popped.
			if (!opening) back.style.display = DisplayStyle.Flex;
			if (onScreen)
			{
				// Docking changes the document bounds. Keep the outgoing page at its screen position.
				phoneBounds = outgoing.worldBound;
				navigation.RegisterCallback<GeometryChangedEvent>(KeepPhoneBounds);
				outgoing.style.width = phoneBounds.width;
				outgoing.style.height = phoneBounds.height;
			}
			outgoing.style.position = Position.Absolute;
			outgoing.style.left = outgoing.style.right = outgoing.style.top = outgoing.style.bottom = 0;
			outgoing.style.display = DisplayStyle.Flex;
			elapsed = 0;
			ApplyOpacity(startOpacity);
		}

		private void KeepPhoneBounds(GeometryChangedEvent _)
		{
			Vector2 origin = navigation.WorldToLocal(phoneBounds.position);
			outgoing.style.left = origin.x;
			outgoing.style.top = origin.y;
		}

		public void Advance(float step)
		{
			if (outgoing == null) return;
			elapsed += step;
			if (elapsed >= 1) Finish();
			else ApplyOpacity(Mathf.SmoothStep(startOpacity, outgoing == match ? 1 : 0, elapsed));
		}

		private void ApplyOpacity(float blend)
		{
			match.style.opacity = 1 - blend;
			palette.style.opacity = blend;
			MapEditor.MapEditor.SetScanFade(blend);
		}

		public void Finish()
		{
			if (outgoing == null) return;
			navigation.UnregisterCallback<GeometryChangedEvent>(KeepPhoneBounds);
			outgoing.style.position = StyleKeyword.Null;
			outgoing.style.left = outgoing.style.right = outgoing.style.top = outgoing.style.bottom = StyleKeyword.Null;
			outgoing.style.width = outgoing.style.height = StyleKeyword.Null;
			if (navigation.CurrentPage != outgoing)
			{
				outgoing.style.display = DisplayStyle.None;
				if (outgoing == palette) back.style.display = DisplayStyle.None;
			}
			match.style.opacity = palette.style.opacity = StyleKeyword.Null;
			MapEditor.MapEditor.SetScanFade(null);
			gameNavigation.SetInputSuspended(false);
			outgoing = null;
		}
	}
}
