using Anaglyph.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Interface
{
	[UxmlElement]
	public sealed partial class PlayerAlertPage : AlertPage
	{
		public PlayerAlertPage() : base(new IconButton("chevron"), new IconButton("chevron"))
		{
			VisualElement content = Title.parent;
			VisualElement actions = new();
			actions.AddToClassList("action-list");
			actions.Add(PrimaryButton);
			actions.Add(SecondaryButton);
			content.Add(actions);

			ScrollView scroll = new() { horizontalScrollerVisibility = ScrollerVisibility.Hidden };
			scroll.AddToClassList("menu-scroll");
			scroll.Add(content);
			Add(scroll);

			// Queued alerts can replace one another without leaving this page.
			NavigatingHere += ResetScroll;
			PrimaryPressed += ResetScroll;
			SecondaryPressed += ResetScroll;

			void ResetScroll() => scroll.scrollOffset = Vector2.zero;
		}
	}
}
