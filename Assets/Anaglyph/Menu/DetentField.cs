using System;
using System.Collections.Generic;
using Unity.Properties;
using UnityEngine;
using UnityEngine.UIElements;
using PointerType = UnityEngine.UIElements.PointerType;

namespace Anaglyph.Menu
{
	/// <summary>
	/// Picks one of a row of marks: icons given as UXML children, or ticks and bar segments
	/// made by <see cref="SetTicks"/> and <see cref="SetSegments(float[])"/>. Press or drag across
	/// the row to choose. The value is the chosen mark's index. Shows its label and, beneath it,
	/// the chosen mark's text (or <see cref="FormatValue"/>'s).
	/// </summary>
	[UxmlElement]
	public partial class DetentField : BaseField<int>
	{
		public new static readonly string ussClassName = "detent-field";
		public static readonly string valueTextUssClassName = ussClassName + "__value";
		public static readonly string marksUssClassName = ussClassName + "__marks";
		public static readonly string tickUssClassName = ussClassName + "__tick";
		public static readonly string segmentUssClassName = ussClassName + "__segment";
		public static readonly string tickMarksUssClassName = marksUssClassName + "--ticks";
		public static readonly string litMarkUssClassName = DetentMark.ussClassName + "--lit";
		public static readonly string hoveredMarkUssClassName = DetentMark.ussClassName + "--hovered";
		public const string IncreaseSoundProperty = "--increase-sound";
		public const string DecreaseSoundProperty = "--decrease-sound";

		private const long StickReleaseGapMs = 70;
		private const long StickRepeatDelayMs = 350;
		private const long StickRepeatIntervalMs = 100;
		private readonly HashSet<int> trackedPointers = new();
		private int stickDirection;
		private long lastStickInput;
		private long nextStickRepeat;

		private readonly VisualElement marks;
		private readonly Label valueText = new();
		private bool cumulative;
		private Func<int, string> formatValue;
		private int pointedIndex = -1;
		private bool suppressPreview;
		private int HoveredIndex => suppressPreview ? -1 : pointedIndex;
		private int pendingTouchId = PointerId.invalidPointerId;
		private Vector2 touchStart;

		public override VisualElement contentContainer => marks ?? this;

		/// <summary>Preview just the pointed-at mark and its label, keeping the selected value lit.</summary>
		public bool PreviewOnHover { get; set; }

		/// <summary>Pick by the drawn edges of unequal segments.</summary>
		public bool UseMarkBounds { get; set; }

		/// <summary>The first mark stands for zero and lights only on its own.</summary>
		public bool FirstMarkIsZero { get; set; }

		/// <summary>Replaces the marks with evenly spaced ticks.</summary>
		public void SetTicks(int count) => ReplaceMarks(count, tickUssClassName, null);

		/// <summary>Replaces the marks with one bar of segments, each as wide as its weight.</summary>
		public void SetSegments(float[] weights) => ReplaceMarks(weights.Length, segmentUssClassName, weights);

		/// <summary>Replaces the marks with one bar of equal segments.</summary>
		public void SetSegments(int count) => ReplaceMarks(count, segmentUssClassName, null);

		private void ReplaceMarks(int count, string markClassName, float[] weights)
		{
			marks.EnableInClassList(tickMarksUssClassName, markClassName == tickUssClassName);
			marks.Clear();
			for (int i = 0; i < count; i++)
			{
				var mark = new DetentMark();
				mark.AddToClassList(markClassName);
				if (markClassName == segmentUssClassName)
					mark.style.flexGrow = weights?[i] ?? 1;
				marks.Add(mark);
			}
			Refresh();
		}

		/// <summary>Adds a USS class to one mark, to give it its own shape.</summary>
		public void AddMarkClass(int index, string className) => marks[index].AddToClassList(className);

		/// <summary>Light every mark up to the chosen one, not only the chosen one.</summary>
		[UxmlAttribute("cumulative")]
		public bool Cumulative
		{
			get => cumulative;
			set
			{
				cumulative = value;
				Refresh();
			}
		}

		/// <summary>Text for a value. Without it, the chosen mark's text shows.</summary>
		public Func<int, string> FormatValue
		{
			get => formatValue;
			set
			{
				formatValue = value;
				Refresh();
			}
		}

		public DetentField() : this(null) { }

		public DetentField(string label) : base(label, new VisualElement())
		{
			AddToClassList(ussClassName);
			marks = this.Q(className: inputUssClassName);
			marks.AddToClassList(marksUssClassName);
			valueText.AddToClassList(valueTextUssClassName);
			hierarchy.Insert(hierarchy.IndexOf(marks), valueText);

			marks.RegisterCallback<PointerDownEvent>(OnPointerDown);
			marks.RegisterCallback<PointerMoveEvent>(OnPointerMove);
			marks.RegisterCallback<PointerUpEvent>(OnPointerUp);
			marks.RegisterCallback<PointerLeaveEvent>(_ => SetHoveredIndex(-1));
			marks.RegisterCallback<PointerCancelEvent>(_ => SetHoveredIndex(-1));
			marks.RegisterCallback<PointerCaptureOutEvent>(evt =>
			{
				if (evt.pointerId == pendingTouchId) pendingTouchId = PointerId.invalidPointerId;
			});
			RegisterCallback<PointerEnterEvent>(evt =>
			{
				if (evt.pointerType == PointerType.tracked) trackedPointers.Add(evt.pointerId);
			});
			RegisterCallback<PointerLeaveEvent>(evt =>
			{
				if (trackedPointers.Remove(evt.pointerId) && trackedPointers.Count == 0) stickDirection = 0;
			});
			RegisterCallback<DetachFromPanelEvent>(_ =>
			{
				trackedPointers.Clear();
				stickDirection = 0;
				SetHoveredIndex(-1);
			});
			RegisterCallback<WheelEvent>(HandleStickScroll);
			RegisterCallback<NavigationMoveEvent>(OnNavigationMove);
			RegisterCallback<AttachToPanelEvent>(_ => Refresh());
		}

		public override void SetValueWithoutNotify(int newValue)
		{
			base.SetValueWithoutNotify(newValue);
			Refresh();
		}

		internal void Refresh()
		{
			RefreshMarks();
			RefreshValueText();
		}

		private void RefreshMarks()
		{
			int hoveredIndex = HoveredIndex;
			int chosen = value;
			// A cumulative choice hidden under a larger hover keeps its own color
			bool hoverShowsOverChoice = !Cumulative || hoveredIndex <= chosen;
			for (int i = 0; i < marks.childCount; i++)
			{
				bool lit = Covers(chosen, i);
				bool hovered = PreviewOnHover
					? i == hoveredIndex && i != chosen
					: Covers(hoveredIndex, i) && (!lit || hoverShowsOverChoice);
				marks[i].EnableInClassList(litMarkUssClassName, lit);
				marks[i].EnableInClassList(hoveredMarkUssClassName, hovered);
			}
		}

		internal void RefreshValueText()
		{
			int hoveredIndex = HoveredIndex;
			bool preview = PreviewOnHover && hoveredIndex >= 0 && hoveredIndex < marks.childCount && hoveredIndex != value;
			if (PreviewOnHover) valueText.EnableInClassList("detent-field__value--preview", preview);
			int chosen = preview ? hoveredIndex : value;
			if (formatValue != null)
				valueText.text = formatValue(chosen);
			else
				valueText.text = chosen >= 0 && chosen < marks.childCount && marks[chosen] is DetentMark mark ? mark.Text : string.Empty;
		}

		private bool Covers(int markedIndex, int i) =>
			i == markedIndex || Cumulative && i < markedIndex && (i > 0 || !FirstMarkIsZero);

		private void SetHoveredIndex(int index)
		{
			if (index == pointedIndex)
				return;
			pointedIndex = index;
			suppressPreview = false;
			RefreshMarks();
			if (PreviewOnHover) RefreshValueText();
		}

		private int NearestMarkIndex(Vector2 panelPosition)
		{
			Vector2 marksLocalPosition = marks.WorldToLocal(panelPosition);
			int nearest = -1;
			float nearestDistance = float.MaxValue;
			for (int i = 0; i < marks.childCount; i++)
			{
				Rect markRect = marks[i].layout;
				float distance = Mathf.Abs(marksLocalPosition.x - markRect.center.x);
				if (UseMarkBounds) distance = Mathf.Max(0, distance - markRect.width * 0.5f);
				if (distance < nearestDistance)
				{
					nearestDistance = distance;
					nearest = i;
				}
			}
			return nearest;
		}

		/// <returns>Whether the chosen mark changed.</returns>
		private bool ChooseMarkUnder(Vector2 panelPosition)
		{
			int nearest = NearestMarkIndex(panelPosition);
			if (nearest < 0 || nearest == value)
				return false;
			value = nearest;
			return true;
		}

		private void FlashChosenMarks()
		{
			for (int i = 0; i < marks.childCount; i++)
				if (Covers(value, i))
					PressClickable.Flash(marks[i]);
		}

		/// <summary>A cumulative field sounds its growing or shrinking; otherwise, and when unchanged, it clicks.</summary>
		private void AnnounceChoiceFrom(int previousValue)
		{
			string soundProperty = !Cumulative || value == previousValue ? ControlActivatedEvent.ClickSoundProperty
				: value > previousValue ? IncreaseSoundProperty : DecreaseSoundProperty;
			ControlActivatedEvent.Send(this, soundProperty);
		}

		private void OnPointerDown(PointerDownEvent evt)
		{
			if (!enabledInHierarchy)
				return;
			marks.CapturePointer(evt.pointerId);
			if (PreviewOnHover) SetHoveredIndex(-1);
			// Let a vertical swipe scroll without committing the mark under the finger.
			if (evt.pointerType == PointerType.touch && GetFirstAncestorOfType<ScrollView>()?.verticalScroller.highValue > 0)
			{
				pendingTouchId = evt.pointerId;
				touchStart = evt.position;
			}
			else
				PressMark(evt.position);
			evt.StopPropagation();
		}

		private void PressMark(Vector2 position)
		{
			int previousValue = value;
			ChooseMarkUnder(position);
			FlashChosenMarks();
			AnnounceChoiceFrom(previousValue);
		}

		private void OnPointerMove(PointerMoveEvent evt)
		{
			if (evt.pointerId == pendingTouchId)
			{
				const float dragThreshold = 10;
				Vector2 delta = (Vector2)evt.position - touchStart;
				if (Mathf.Max(Mathf.Abs(delta.x), Mathf.Abs(delta.y)) < dragThreshold) return;
				pendingTouchId = PointerId.invalidPointerId;
				if (Mathf.Abs(delta.y) >= Mathf.Abs(delta.x))
				{
					marks.ReleasePointer(evt.pointerId);
					return;
				}
				PressMark(evt.position);
			}
			// ScrollView also listens on the element holding the pointer.
			if (evt.pointerType == PointerType.touch && marks.HasPointerCapture(evt.pointerId))
				evt.StopImmediatePropagation();
			if (enabledInHierarchy && (!suppressPreview || evt.timestamp - lastStickInput > StickReleaseGapMs))
				SetHoveredIndex(NearestMarkIndex(evt.position));
			// each detent crossed while dragging clicks
			int previousValue = value;
			if (marks.HasPointerCapture(evt.pointerId) && ChooseMarkUnder(evt.position))
				AnnounceChoiceFrom(previousValue);
		}

		private void OnPointerUp(PointerUpEvent evt)
		{
			if (evt.pointerId == pendingTouchId)
			{
				pendingTouchId = PointerId.invalidPointerId;
				if (enabledInHierarchy && marks.HasPointerCapture(evt.pointerId)) PressMark(touchStart);
			}
			if (marks.HasPointerCapture(evt.pointerId))
				marks.ReleasePointer(evt.pointerId);
			if (PreviewOnHover) SetHoveredIndex(-1);
		}

		private void HandleStickScroll(WheelEvent evt)
		{
			if (trackedPointers.Count == 0 || !enabledInHierarchy || evt.pressedButtons != 0) return;
			float horizontal = Mathf.Abs(evt.delta.x);
			if (horizontal < 0.5f || horizontal < Mathf.Abs(evt.delta.y)) return;
			evt.StopPropagation();

			// XRI sends scroll each frame while held, with no event at neutral.
			int direction = evt.delta.x > 0 ? 1 : -1;
			bool firstStep = direction != stickDirection || evt.timestamp - lastStickInput > StickReleaseGapMs;
			lastStickInput = evt.timestamp;
			if (!firstStep && evt.timestamp < nextStickRepeat) return;
			nextStickRepeat = evt.timestamp + (firstStep ? StickRepeatDelayMs : StickRepeatIntervalMs);
			stickDirection = direction;
			// Keep the committed value visible until the ray moves to another mark.
			suppressPreview = true;
			Step(direction);
		}

		private void OnNavigationMove(NavigationMoveEvent evt)
		{
			int step = evt.direction switch
			{
				NavigationMoveEvent.Direction.Left => -1,
				NavigationMoveEvent.Direction.Right => 1,
				_ => 0,
			};
			if (step == 0 || marks.childCount == 0)
				return;
			Step(step);
			evt.StopPropagation();
		}

		private void Step(int step)
		{
			int previousValue = value;
			int next = previousValue + step;
			if (next < 0 || next >= marks.childCount)
			{
				Refresh();
				return;
			}
			value = next;
			FlashChosenMarks();
			AnnounceChoiceFrom(previousValue);
		}
	}

	/// <summary>One choice in a <see cref="DetentField"/>; its text names the choice.</summary>
	[UxmlElement]
	public partial class DetentMark : VisualElement
	{
		public static readonly string ussClassName = "detent-field__mark";

		private string text = string.Empty;

		[UxmlAttribute("text"), CreateProperty]
		public string Text
		{
			get => text;
			set
			{
				text = value ?? string.Empty;
				GetFirstAncestorOfType<DetentField>()?.RefreshValueText();
			}
		}

		public DetentMark()
		{
			AddToClassList(ussClassName);
		}
	}
}
