using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>A single font glyph fitted to its box using the source image's proportions.</summary>
	[UxmlElement]
	public sealed partial class Icon : TextElement
	{
		public new static readonly string ussClassName = "menu-icon";
		private static readonly CustomStyleProperty<int> CodeProperty = new("--icon-code");
		private static readonly CustomStyleProperty<float> AspectProperty = new("--icon-aspect");

		private VectorImage fallback;
		private string symbol;
		private float aspect = 1;
		private bool stretch;

		[UxmlAttribute("glyph")]
		public string Symbol
		{
			get => symbol;
			set
			{
				if (symbol == value) return;
				fallback = null;
				if (!string.IsNullOrEmpty(symbol)) RemoveFromClassList($"{ussClassName}--{symbol}");
				symbol = value;
				if (!string.IsNullOrEmpty(symbol)) AddToClassList($"{ussClassName}--{symbol}");
			}
		}

		[UxmlAttribute]
		public bool Stretch
		{
			get => stretch;
			set
			{
				if (stretch == value) return;
				stretch = value;
				if (!stretch) style.scale = StyleKeyword.Null;
				Fit();
			}
		}

		public Icon()
		{
			AddToClassList(ussClassName);
			pickingMode = PickingMode.Ignore;
			languageDirection = LanguageDirection.LTR;
			enableRichText = false;
			RegisterCallback<CustomStyleResolvedEvent>(HandleStyleResolved);
			RegisterCallback<GeometryChangedEvent>(HandleGeometryChanged);
		}

		public Icon(string symbol) : this() => Symbol = symbol;

		public Icon(VectorImage image) : this() => SetImage(image);

		// Catalogs can also supply artwork outside the icon font.
		public void SetImage(VectorImage image)
		{
			Symbol = image.name.Replace(' ', '-');
			fallback = image;
		}

		private void HandleStyleResolved(CustomStyleResolvedEvent change)
		{
			ICustomStyle properties = change.customStyle;
			INotifyValueChanged<string> glyph = this;
			if (properties.TryGetValue(CodeProperty, out int code) && code > 0)
			{
				if (text.Length != 1 || text[0] != code) glyph.SetValueWithoutNotify(((char)code).ToString());
			}
			else if (text.Length != 0) glyph.SetValueWithoutNotify(string.Empty);

			if (fallback != null && text.Length == 0)
			{
				style.backgroundImage = new StyleBackground(fallback);
				style.unityBackgroundImageTintColor = resolvedStyle.color;
			}
			else if (style.backgroundImage.value.vectorImage != null) style.backgroundImage = StyleKeyword.Null;

			float ratio = properties.TryGetValue(AspectProperty, out float value) ? value : 1;
			if (ratio == aspect) return;
			aspect = ratio;
			Fit();
		}

		private void HandleGeometryChanged(GeometryChangedEvent change)
		{
			if (change.newRect.size != change.oldRect.size) Fit();
		}

		private void Fit()
		{
			Vector2 size = contentRect.size;
			if (!(size.x > 0 && size.y > 0)) return;
			style.fontSize = stretch ? size.y : Mathf.Min(size.y, size.x / aspect);
			if (stretch) style.scale = new Scale(new Vector3(size.x / (aspect * size.y), 1, 1));
		}
	}
}
