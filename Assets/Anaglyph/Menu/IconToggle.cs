using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>Toggle with a font checkmark inside the standard indicator.</summary>
	[UxmlElement]
	public sealed partial class IconToggle : Toggle
	{
		public IconToggle() => this.Q(className: checkmarkUssClassName).Add(new Icon("check"));
	}
}
