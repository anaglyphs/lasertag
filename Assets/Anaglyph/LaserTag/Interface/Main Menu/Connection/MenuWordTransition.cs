using System;
using Anaglyph.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Expands an XR page from its launcher while the action label becomes the heading.</summary>
	internal sealed class MenuWordTransition
	{
		private readonly Label word;
		public string ConnectionButton { get; set; }
		public bool Hosting { get; set; }

		public MenuWordTransition(Label word) => this.word = word;

		private static NavPage Content(NavPage page) => page.name == "match-session-page"
			? page.Q<NavView>("match-nav").CurrentPage ?? page : page;

		private VisualElement Launcher(NavPage parent, NavPage page)
		{
			string buttonName = (parent.name, page.name) switch
			{
				("home-page", "host-settings-page") => "host-settings-button",
				("home-page", "join-page") => "join-button",
				("join-page", "manual-connect-page") => "manual-connect-button",
				("home-page" or "match-session-page", "settings-page") => "open-settings-button",
				("settings-page", "console-page") => "console-button",
				("home-page", "match-session-page") => Hosting ? "host-settings-button" : "join-button",
				(_, "match-session-page") => ConnectionButton,
				_ => null
			};
			if (buttonName == null) return null;
			Button button = Content(parent).Q<Button>(buttonName);
			return button?.Q<Label>(className: "action-word") ?? (VisualElement)button;
		}

		public static void Fade(NavPage previous, NavPage next, float progress)
		{
			if (progress >= 1)
			{
				previous.style.opacity = next.style.opacity = StyleKeyword.Null;
				return;
			}
			previous.style.opacity = 1 - Mathf.Clamp01(progress * 3);
			next.style.opacity = Mathf.InverseLerp(0.14f, 0.7f, progress);
		}

		public Action<float> Begin(NavPage previous, NavPage next, MenuWorldTitles titles)
		{
			VisualElement launcher = Launcher(previous, next);
			bool opening = launcher != null;
			if (!opening) launcher = Launcher(next, previous);
			NavPage page = opening ? next : previous;
			Label heading = Content(page).Q<Label>(className: "menu-word");
			Label action = launcher as Label;
			if (heading == null || launcher == null)
			{
				if (next.name == "match-session-page" || previous.name == "match-session-page")
					return progress => Fade(previous, next, progress);
				return null;
			}

			bool sameWord = action != null && heading.text == action.text;
			(StyleTransformOrigin, StyleScale, StyleTranslate) originalTransform = (page.style.transformOrigin, page.style.scale, page.style.translate);
			word.style.display = DisplayStyle.Flex;
			word.style.opacity = 0;
			if (opening) heading.style.visibility = Visibility.Hidden;

			return progress =>
			{
				if (progress >= 1)
				{
					Fade(previous, next, 1);
					(page.style.transformOrigin, page.style.scale, page.style.translate) = originalTransform;
					word.style.display = StyleKeyword.Null;
					heading.style.visibility = StyleKeyword.Null;
					titles?.EndMotion();
					if (sameWord) action.style.visibility = StyleKeyword.Null;
					return;
				}

				float eased = Mathf.SmoothStep(0, 1, progress);
				float amount = opening ? eased : 1 - eased;
				previous.style.opacity = 1 - Mathf.Clamp01(eased * 2);
				next.style.opacity = Mathf.Clamp01(eased * 1.5f);

				if (!(heading.layout.width > 0 && launcher.layout.width > 0)) return;
				if (!(word.layout.width > 0) && titles?.Enabled != true) return;

				heading.style.visibility = Visibility.Hidden;
				if (sameWord) action.style.visibility = Visibility.Hidden;

				// Both points are in the stationary parent, independent of the previous frame's scale.
				Vector2 start = launcher.ChangeCoordinatesTo(page.parent, launcher.contentRect.center);
				Vector2 anchor = heading.ChangeCoordinatesTo(page, heading.contentRect.center);
				Vector2 end = page.layout.position + anchor;
				Vector2 position = Vector2.Lerp(start, end, amount);
				float headingSize = titles?.FontSize(heading) ?? heading.resolvedStyle.fontSize;
				float size = Mathf.Lerp(action == null ? 8 : action.resolvedStyle.fontSize, headingSize, amount);
				float pageScale = size / headingSize;
				page.style.transformOrigin = new TransformOrigin(anchor.x, anchor.y);
				page.style.translate = new Translate(position.x - end.x, position.y - end.y);
				page.style.scale = new Scale(new Vector3(pageScale, pageScale, 1));

				Color color = Color.Lerp(launcher.resolvedStyle.color, heading.resolvedStyle.color, amount);
				float opacity = Mathf.Lerp(sameWord ? 1 : 0, heading.resolvedStyle.opacity, amount);
				if (opening && !sameWord)
					opacity += 0.65f * Mathf.Sin(Mathf.PI * amount);
				if (titles?.Enabled == true)
				{
					titles.Move(heading, page.parent, position, pageScale, amount, color, opacity);
					word.style.opacity = 0;
					return;
				}

				word.text = heading.text;
				Vector2 offset = page.parent.ChangeCoordinatesTo(word.parent, position) - word.layout.center;
				float wordScale = size / word.resolvedStyle.fontSize;
				word.style.translate = new Translate(offset.x, offset.y);
				word.style.scale = new Scale(new Vector3(wordScale, wordScale, 1));
				word.style.color = color;
				word.style.opacity = opacity;
			};
		}
	}
}
