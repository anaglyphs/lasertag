using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>A button whose caption sizes the hit area independently of its icon.</summary>
	[UxmlElement]
	public partial class IconButton : Button
	{
		private readonly Icon icon = new();
		private TextElement caption;

		[UxmlAttribute("glyph")]
		public string Glyph
		{
			get => icon.Symbol;
			set => icon.Symbol = value;
		}

		// UI Toolkit only measures a button's own text while it has no children.
		public override string text
		{
			get => caption?.text ?? string.Empty;
			set
			{
				if (caption == null)
				{
					if (string.IsNullOrEmpty(value)) return;
					caption = new TextElement { pickingMode = PickingMode.Ignore };
					caption.AddToClassList("icon-button__caption");
					Add(caption);
				}

				caption.text = value;
			}
		}

		public IconButton() => Add(icon);

		public IconButton(string glyph) : this() => Glyph = glyph;
	}
}
