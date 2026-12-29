using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>
	/// A vertical list shown one page at a time. Children are packed into pages that fit the viewport;
	/// the current page's children are spread evenly over its full height and the rest are hidden. Swipe, wheel, the chevrons
	/// or a section of the page bar on the right change page. The bar's chevrons above and below its sections
	/// show when there is a page that way. One page hides the page bar.
	/// </summary>
	[UxmlElement]
	public partial class PagedView : VisualElement
	{
		public static readonly string ussClassName = "paged-view";
		public static readonly string viewportUssClassName = ussClassName + "__viewport";
		public static readonly string contentUssClassName = ussClassName + "__content";
		public static readonly string chevronUssClassName = ussClassName + "__chevron";
		public static readonly string previousChevronUssClassName = chevronUssClassName + "--previous";
		public static readonly string nextChevronUssClassName = chevronUssClassName + "--next";
		public static readonly string chevronIconUssClassName = chevronUssClassName + "-icon";
		public static readonly string pageBarUssClassName = ussClassName + "__page-bar";
		public static readonly string pageSectionsUssClassName = ussClassName + "__page-sections";
		public static readonly string pageSectionUssClassName = ussClassName + "__page-section";
		public static readonly string selectedPageSectionUssClassName = pageSectionUssClassName + "--selected";

		private const float SwipeDecideDistance = 12;
		private const float SwipePageDistance = 40;
		// A stick held past the dead zone scrolls every frame; a pause longer than the gap starts a new flick
		private const float WheelDeadZone = 0.5f;
		private const long WheelGestureGapMs = 100;
		private const long WheelHoldRepeatMs = 400;
		private const float SlideSeconds = 0.15f;

		private readonly VisualElement viewport = new();
		private readonly VisualElement content = new();
		private readonly VisualElement previousChevron;
		private readonly VisualElement nextChevron;
		private readonly VisualElement pageBar = new();
		private readonly VisualElement pageSections = new();

		private readonly List<int> pageFirstChildIndices = new();
		private int currentPage;
		// Pages kept visible while the content slides; collapses to the current page when the slide ends
		private int firstVisiblePage, lastVisiblePage;
		private float shownOffset, targetOffset, slideFromOffset;
		private double slideStartSeconds;
		private IVisualElementScheduledItem slideStep;

		private int swipePointerId = PointerId.invalidPointerId;
		private Vector2 swipeStart;
		private bool swiping, swipeSpent;
		private long lastWheelEventTimestamp = long.MinValue / 2, lastWheelTurnTimestamp = long.MinValue / 2;

		public override VisualElement contentContainer => content;

		public int PageCount => Mathf.Max(1, pageFirstChildIndices.Count);

		public int CurrentPage => currentPage;

		public PagedView()
		{
			AddToClassList(ussClassName);
			style.flexDirection = FlexDirection.Row;

			previousChevron = CreateChevron(previousChevronUssClassName, () => GoToPage(currentPage - 1));
			nextChevron = CreateChevron(nextChevronUssClassName, () => GoToPage(currentPage + 1));

			viewport.AddToClassList(viewportUssClassName);
			viewport.style.flexGrow = 1;
			viewport.style.flexShrink = 1;
			viewport.style.overflow = Overflow.Hidden;

			content.AddToClassList(contentUssClassName);
			content.usageHints |= UsageHints.DynamicTransform;
			content.style.position = Position.Absolute;
			content.style.left = 0;
			content.style.right = 0;
			content.style.top = 0;

			viewport.Add(content);
			hierarchy.Add(viewport);

			pageSections.AddToClassList(pageSectionsUssClassName);
			pageSections.style.flexGrow = 1;
			pageBar.AddToClassList(pageBarUssClassName);
			pageBar.Add(previousChevron);
			pageBar.Add(pageSections);
			pageBar.Add(nextChevron);
			hierarchy.Add(pageBar);

			viewport.RegisterCallback<GeometryChangedEvent>(_ => Repaginate());
			content.RegisterCallback<GeometryChangedEvent>(_ => Repaginate());
			RegisterCallback<WheelEvent>(OnWheel);
			viewport.RegisterCallback<PointerDownEvent>(OnPointerDown, TrickleDown.TrickleDown);
			viewport.RegisterCallback<PointerMoveEvent>(OnPointerMove, TrickleDown.TrickleDown);
			viewport.RegisterCallback<PointerUpEvent>(OnPointerUp, TrickleDown.TrickleDown);
			viewport.RegisterCallback<PointerCancelEvent>(_ => EndSwipe());
			viewport.RegisterCallback<PointerCaptureOutEvent>(evt =>
			{
				if (evt.target == viewport) EndSwipe();
			});

			EndSlide();
		}

		public void GoToPage(int page)
		{
			int clampedPage = Mathf.Clamp(page, 0, PageCount - 1);
			if (clampedPage == currentPage) return;
			firstVisiblePage = Mathf.Min(firstVisiblePage, currentPage, clampedPage);
			lastVisiblePage = Mathf.Max(lastVisiblePage, currentPage, clampedPage);
			currentPage = clampedPage;
			ShowPage();

			slideFromOffset = shownOffset;
			slideStartSeconds = Time.realtimeSinceStartupAsDouble;
			slideStep ??= schedule.Execute(StepSlide).Every(0);
			slideStep.Resume();
		}

		private void StepSlide()
		{
			float progress = Mathf.Clamp01((float)(Time.realtimeSinceStartupAsDouble - slideStartSeconds) / SlideSeconds);
			float easeOutCubic = 1 - Mathf.Pow(1 - progress, 3);
			SetShownOffset(Mathf.Lerp(slideFromOffset, targetOffset, easeOutCubic));
			if (progress >= 1) EndSlide();
		}

		/// <summary>Lands on the current page and hides the pages slid past.</summary>
		private void EndSlide()
		{
			slideStep?.Pause();
			firstVisiblePage = lastVisiblePage = currentPage;
			ShowPage();
			SetShownOffset(targetOffset);
		}

		private void SetShownOffset(float offset)
		{
			shownOffset = offset;
			content.style.translate = new Translate(0, offset);
		}

		/// <summary>Turns to the page holding <paramref name="child"/>.</summary>
		public void GoToPageOf(VisualElement child)
		{
			int childIndex = content.IndexOf(child);
			for (int page = pageFirstChildIndices.Count - 1; page >= 0; page--)
				if (childIndex >= pageFirstChildIndices[page])
				{
					GoToPage(page);
					return;
				}
		}

		private static VisualElement CreateChevron(string directionClassName, System.Action turnPage)
		{
			var chevron = new VisualElement();
			chevron.AddToClassList(chevronUssClassName);
			chevron.AddToClassList(directionClassName);
			VisualElement icon = new() { pickingMode = PickingMode.Ignore };
			icon.Add(new Icon("chevron"));
			icon.AddToClassList(chevronIconUssClassName);
			chevron.Add(icon);
			chevron.AddManipulator(new PressClickable(turnPage));
			return chevron;
		}

		private static bool IsShown(VisualElement child) => child.resolvedStyle.display != DisplayStyle.None;

		private static float OuterTop(VisualElement child) => child.layout.yMin - child.resolvedStyle.marginTop;

		private static float OuterBottom(VisualElement child) => child.layout.yMax + child.resolvedStyle.marginBottom;

		private void Repaginate()
		{
			float viewportHeight = viewport.layout.height;
			if (float.IsNaN(viewportHeight) || viewportHeight <= 0) return;

			int firstChildOnCurrentPage = currentPage < pageFirstChildIndices.Count ? pageFirstChildIndices[currentPage] : 0;

			pageFirstChildIndices.Clear();
			float pageTop = 0;
			for (int i = 0; i < content.childCount; i++)
			{
				VisualElement child = content[i];
				if (!IsShown(child)) continue;
				bool startsPage = pageFirstChildIndices.Count == 0 || OuterBottom(child) - pageTop > viewportHeight;
				if (!startsPage) continue;
				pageFirstChildIndices.Add(i);
				pageTop = OuterTop(child);
			}

			currentPage = 0;
			for (int page = 0; page < pageFirstChildIndices.Count; page++)
				if (pageFirstChildIndices[page] <= firstChildOnCurrentPage)
					currentPage = page;
			RebuildPageBar();
			EndSlide();
		}

		private void RebuildPageBar()
		{
			if (pageSections.childCount != PageCount)
			{
				pageSections.Clear();
				for (int page = 0; page < PageCount; page++)
				{
					int targetPage = page;
					var section = new VisualElement { style = { flexGrow = 1 } };
					section.AddToClassList(pageSectionUssClassName);
					section.AddToClassList(PressClickable.noFlashUssClassName);
					section.AddManipulator(new PressClickable(() => GoToPage(targetPage)));
					pageSections.Add(section);
				}
			}
			pageBar.style.display = PageCount > 1 ? DisplayStyle.Flex : DisplayStyle.None;
		}

		/// <summary>
		/// Places each page in its own viewport-tall slot, its children spread to fill it, and aims the slide at the current slot.
		/// </summary>
		private void ShowPage()
		{
			float viewportHeight = viewport.layout.height;
			bool measurable = !float.IsNaN(viewportHeight) && viewportHeight > 0;
			int firstVisibleChild = FirstChildOfPage(firstVisiblePage);
			int endVisibleChild = EndChildOfPage(lastVisiblePage);

			for (int page = 0; page < PageCount; page++)
			{
				int firstChild = FirstChildOfPage(page);
				int endChild = EndChildOfPage(page);

				float pageTop = float.MaxValue, pageBottom = float.MinValue;
				int shownCount = 0;
				for (int i = firstChild; i < endChild; i++)
				{
					if (!IsShown(content[i])) continue;
					shownCount++;
					pageTop = Mathf.Min(pageTop, OuterTop(content[i]));
					pageBottom = Mathf.Max(pageBottom, OuterBottom(content[i]));
				}

				bool pageMeasurable = measurable && pageTop <= pageBottom;
				float spareHeight = pageMeasurable ? viewportHeight - (pageBottom - pageTop) : 0;
				// Several pages: equal gaps above, between and below the children. One page: packed at the top
				float gap = PageCount > 1 ? spareHeight / (shownCount + 1) : 0;
				float slotOffset = pageMeasurable ? page * viewportHeight - pageTop : 0;
				int shownIndex = 0;
				for (int i = firstChild; i < endChild; i++)
				{
					content[i].style.translate = new Translate(0, slotOffset + (shownIndex + 1) * gap);
					content[i].style.visibility = i >= firstVisibleChild && i < endVisibleChild ? Visibility.Visible : Visibility.Hidden;
					if (IsShown(content[i])) shownIndex++;
				}
			}

			targetOffset = measurable ? -currentPage * viewportHeight : 0;

			previousChevron.style.visibility = currentPage > 0 ? Visibility.Visible : Visibility.Hidden;
			nextChevron.style.visibility = currentPage < PageCount - 1 ? Visibility.Visible : Visibility.Hidden;
			for (int page = 0; page < pageSections.childCount; page++)
				pageSections[page].EnableInClassList(selectedPageSectionUssClassName, page == currentPage);
		}

		private int FirstChildOfPage(int page) => page < pageFirstChildIndices.Count ? pageFirstChildIndices[page] : 0;

		private int EndChildOfPage(int page) => page + 1 < pageFirstChildIndices.Count ? pageFirstChildIndices[page + 1] : content.childCount;

		private void OnWheel(WheelEvent evt)
		{
			if (Mathf.Abs(evt.delta.y) < WheelDeadZone || Mathf.Abs(evt.delta.y) < Mathf.Abs(evt.delta.x)) return;
			evt.StopPropagation();
			bool startsFlick = evt.timestamp - lastWheelEventTimestamp > WheelGestureGapMs;
			lastWheelEventTimestamp = evt.timestamp;
			if (!startsFlick && evt.timestamp - lastWheelTurnTimestamp < WheelHoldRepeatMs) return;
			lastWheelTurnTimestamp = evt.timestamp;
			GoToPage(currentPage + (evt.delta.y > 0 ? 1 : -1));
		}

		private void OnPointerDown(PointerDownEvent evt)
		{
			swipePointerId = evt.pointerId;
			swipeStart = evt.position;
			swiping = false;
			swipeSpent = false;
		}

		private void OnPointerMove(PointerMoveEvent evt)
		{
			if (evt.pointerId != swipePointerId) return;
			Vector2 travel = (Vector2)evt.position - swipeStart;

			if (!swiping)
			{
				if (travel.magnitude < SwipeDecideDistance) return;
				if (Mathf.Abs(travel.y) <= Mathf.Abs(travel.x))
				{
					EndSwipe();
					return;
				}
				swiping = true;
				viewport.CapturePointer(evt.pointerId);
			}

			evt.StopPropagation();
			if (swipeSpent || Mathf.Abs(travel.y) < SwipePageDistance) return;
			swipeSpent = true;
			GoToPage(currentPage + (travel.y < 0 ? 1 : -1));
		}

		private void OnPointerUp(PointerUpEvent evt)
		{
			if (evt.pointerId != swipePointerId) return;
			if (swiping) evt.StopPropagation();
			if (viewport.HasPointerCapture(evt.pointerId)) viewport.ReleasePointer(evt.pointerId);
			EndSwipe();
		}

		private void EndSwipe()
		{
			swipePointerId = PointerId.invalidPointerId;
			swiping = false;
		}
	}
}
