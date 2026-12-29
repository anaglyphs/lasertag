using UnityEngine.UIElements;
using Unity.Properties;

namespace Anaglyph.Menu
{
	/// <summary>
	/// Title bar for a <see cref="NavPage"/>: a back button followed by the page
	/// title. The back button navigates through the enclosing <see cref="NavView"/>,
	/// which shows and hides it according to the page's
	/// <see cref="NavPage.ShowBackButton"/> and the current history.
	/// </summary>
	[UxmlElement]
	public sealed partial class NavHeader : VisualElement
	{
		public static readonly string ussClassName = "nav-header";
		public static readonly string titleUssClassName = "nav-header__title";
		public static readonly string backButtonUssClassName = "nav-header__back-button";
		public static readonly string withoutBackButtonUssClassName = "nav-header--without-back-button";

		private readonly Label titleLabel = new();
		private readonly NavButton backButton = new() { Glyph = "back-chevron" };
		private string title;

		[UxmlAttribute("back-text"), CreateProperty]
		public string BackText
		{
			get => backButton.text;
			set => backButton.text = value;
		}

		/// <summary>The authored title; it displays in capitals.</summary>
		[UxmlAttribute("title"), CreateProperty]
		public string Title
		{
			get => title;
			set
			{
				title = value;
				titleLabel.text = value?.ToUpperInvariant();
			}
		}

		public NavHeader()
		{
			AddToClassList(ussClassName);

			backButton.AddToClassList(backButtonUssClassName);
			titleLabel.AddToClassList(titleUssClassName);

			hierarchy.Add(backButton);
			hierarchy.Add(titleLabel);
		}

		/// <summary>Shows or hides the back button; without it the title moves to the start.</summary>
		internal void SetBackButtonShown(bool shown)
		{
			backButton.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
			EnableInClassList(withoutBackButtonUssClassName, !shown);
		}
	}
}
