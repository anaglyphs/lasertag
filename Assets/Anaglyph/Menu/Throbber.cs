using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>A stepped activity indicator sized by its bounds and tinted by the USS text color.</summary>
	[UxmlElement]
	public sealed partial class Throbber : VisualElement
	{
		private const int Spokes = 8;
		private readonly IVisualElementScheduledItem animation;
		private int step;
		private bool running = true;

		[UxmlAttribute]
		public bool Running
		{
			get => running;
			set
			{
				if (running == value) return;
				running = value;
				UpdateAnimation();
			}
		}

		public Throbber()
		{
			pickingMode = PickingMode.Ignore;
			AddToClassList("throbber");
			generateVisualContent += Draw;
			animation = schedule.Execute(Advance).Every(100);
			animation.Pause();
			RegisterCallback<GeometryChangedEvent>(_ => UpdateAnimation());
		}

		private void UpdateAnimation()
		{
			if (running && contentRect.width > 0 && contentRect.height > 0)
				animation.Resume();
			else
				animation.Pause();
		}

		private void Advance()
		{
			step = (step + 1) % Spokes;
			MarkDirtyRepaint();
		}

		private void Draw(MeshGenerationContext context)
		{
			Rect bounds = contentRect;
			float radius = Mathf.Min(bounds.width, bounds.height) * 0.48f;
			if (radius < 1) return;

			Painter2D painter = context.painter2D;
			painter.lineWidth = radius * 0.24f;
			for (int i = 0; i < Spokes; i++)
			{
				float angle = (step - i) * (2 * Mathf.PI / Spokes);
				Vector2 offset = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
				Color tint = resolvedStyle.color;
				tint.a *= 1f - 0.8f * i / (Spokes - 1);
				painter.strokeColor = tint;
				painter.BeginPath();
				painter.MoveTo(bounds.center + offset * 0.48f);
				painter.LineTo(bounds.center + offset);
				painter.Stroke();
			}
		}
	}
}
