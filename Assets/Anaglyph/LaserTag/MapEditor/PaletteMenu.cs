using System;
using System.Collections.Generic;
using Anaglyph.Debugging;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>
	/// Builds the palette's object categories and thumbnails from the map object database and
	/// selects what the editor tool places.
	/// </summary>
	[RequireComponent(typeof(UIDocument))]
	public class PaletteMenu : MonoBehaviour
	{
		[SerializeField] private MapObjectDatabase database;

		[Tooltip("Tint each object's icon with the team color its prefab is set to")]
		[SerializeField] private bool tintIconsWithTeamColors;

		private VisualElement categoryRail;
		private ScrollView objectGrid;
		private Button doneButton;
		private Button deleteObjectButton;

		private readonly List<(MapObjectDatabase.Category category, Button button)> categoryButtons = new();
		private readonly List<(MapObject prefab, Button button)> objectButtons = new();

		private MapObjectDatabase.Category selectedCategory;
		private MapObject selectedPrefab;

		private void OnEnable()
		{
			UIDocument document = GetComponent<UIDocument>();
			VisualElement root = document?.rootVisualElement;
			if (root == null)
				throw new InvalidOperationException(
					"PaletteMenu requires an enabled UIDocument with a visual tree.");

			// must happen before anything subscribes to Button.clicked
			root.MakeButtonsActOnPress();

			categoryRail = Require<VisualElement>(root, "category-rail");
			objectGrid = Require<ScrollView>(root, "object-grid");
			doneButton = Require<Button>(root, "done-button");
			deleteObjectButton = Require<Button>(root, "delete-object-button");
			MenuCopy.Changed += OnCopyChanged;
			AnaglyphDebugging.DebugModeChanged += OnDebugModeChanged;
			MapEditorTool.ModeChanged += OnToolModeChanged;
			doneButton.clicked += OnDoneClicked;
			deleteObjectButton.clicked += OnDeleteObjectClicked;
			RebuildRail();
			OnToolModeChanged(MapEditorTool.CurrentMode);
		}

		private void OnDisable()
		{
			MenuCopy.Changed -= OnCopyChanged;
			AnaglyphDebugging.DebugModeChanged -= OnDebugModeChanged;
			MapEditorTool.ModeChanged -= OnToolModeChanged;
			if (doneButton != null) doneButton.clicked -= OnDoneClicked;
			if (deleteObjectButton != null) deleteObjectButton.clicked -= OnDeleteObjectClicked;
			categoryButtons.Clear();
			objectButtons.Clear();
		}

		private void OnDebugModeChanged(bool debugMode) => RebuildRail();
		private void OnCopyChanged() => RebuildRail();

		private static void OnDoneClicked() => MapEditor.SetActive(false);

		private static void OnDeleteObjectClicked() => MapEditorTool.DominantHand?.TryDelete();

		// shown where the style sheet says deleting needs a button; pressable while there is an object to delete
		private void RefreshDeleteObjectButton()
		{
			if (deleteObjectButton.resolvedStyle.display == DisplayStyle.None) return;
			MapEditorTool tool = MapEditorTool.DominantHand;
			deleteObjectButton.SetEnabled(tool != null && tool.isActiveAndEnabled && tool.IsAimingAtObject);
		}

		private void OnToolModeChanged(MapEditorTool.Mode mode)
		{
			selectedPrefab = MapEditorTool.SelectedObject;
			RefreshHighlights();
		}

		private void Update() => RefreshDeleteObjectButton();

		// ------- building --------------------------------------------

		private void RebuildRail()
		{
			categoryRail.Clear();
			categoryButtons.Clear();

			if (database == null)
			{
					ShowGridMessage(MenuCopy.Get("PaletteMenu", "error.no-database"), "warning");
				return;
			}

			foreach (MapObjectDatabase.Category category in database.Categories)
			{
				Button button = MakeThumbnailButton("palette-tab", category.Icon, category.Name);
				MapObjectDatabase.Category captured = category;
				button.clicked += () => SelectCategory(captured);

				categoryRail.Add(button);
				categoryButtons.Add((category, button));
			}

			// Whatever was open stays open, unless it left the database.
			bool selectionStillListed = false;
			foreach ((MapObjectDatabase.Category category, Button _) in categoryButtons)
				selectionStillListed |= category == selectedCategory;

			if (!selectionStillListed)
				selectedCategory = categoryButtons.Count > 0 ? categoryButtons[0].category : null;

			// one category needs no tabs
			categoryRail.style.display = categoryButtons.Count > 1 ? DisplayStyle.Flex : DisplayStyle.None;

			RebuildGrid();
		}

		private void RebuildGrid()
		{
			objectGrid.Clear();
			objectButtons.Clear();

			if (selectedCategory == null)
			{
				ShowGridMessage(MenuCopy.Get("PaletteMenu", "empty.categories"), "body-copy");
				return;
			}

			foreach (MapObjectDatabase.Entry entry in selectedCategory.Objects)
			{
				// A half-authored entry is skipped rather than made unplaceable-but-clickable.
				if (entry.Prefab == null || !entry.OfferedInPalette(AnaglyphDebugging.DebugMode))
					continue;

				Button button = MakeThumbnailButton("palette-item", entry.Icon, entry.DisplayName);
				if (tintIconsWithTeamColors) TintWithTeamColor(button, entry.Prefab);
				MapObject captured = entry.Prefab;
				button.clicked += () => SelectObject(captured);

				objectGrid.Add(button);
				objectButtons.Add((entry.Prefab, button));
			}

			if (objectButtons.Count == 0)
				ShowGridMessage(MenuCopy.Get("PaletteMenu", "empty.objects"), "body-copy");

			RefreshHighlights();
		}

		private void ShowGridMessage(string message, string className)
		{
			objectGrid.Clear();
			objectButtons.Clear();

			Label label = new(message);
			label.AddToClassList(className);
			objectGrid.Add(label);
		}

		/// <summary>An icon above its name, for both the category tabs and the object grid.</summary>
		private static Button MakeThumbnailButton(string className, VectorImage icon, string caption)
		{
			Button button = new();
			button.MakeActOnPress(); // built after the tree-wide pass, so it opts in itself
			button.AddToClassList(className);

			VisualElement thumbnail = new();
			thumbnail.AddToClassList($"{className}-icon");

			// Until an icon exists the empty frame is the placeholder; the caption names it.
			if (icon != null)
				thumbnail.style.backgroundImage = new StyleBackground(icon);

			button.Add(thumbnail);

			Label label = new(caption);
			label.AddToClassList($"{className}-label");
			button.Add(label);

			return button;
		}

		// an object with no team keeps the style sheet's tint
		private static void TintWithTeamColor(Button button, MapObject prefab)
		{
			TeamOwner owner = prefab.GetComponentInChildren<TeamOwner>(true);
			if (owner == null || owner.Team == 0) return;
			button.Q(className: "palette-item-icon").style.unityBackgroundImageTintColor = Teams.Colors[owner.Team];
		}

		// ------- selection -------------------------------------------

		private void SelectCategory(MapObjectDatabase.Category category)
		{
			if (selectedCategory == category)
				return;

			selectedCategory = category;
			RebuildGrid();
		}

		private void SelectObject(MapObject prefab)
		{
			selectedPrefab = prefab;
			MapEditorTool.SetMode(MapEditorTool.Mode.Place, prefab);
			RefreshHighlights();
		}

		private void RefreshHighlights()
		{
			foreach ((MapObjectDatabase.Category category, Button button) in categoryButtons)
				SetSelected(button, category == selectedCategory);

			foreach ((MapObject prefab, Button button) in objectButtons)
				SetSelected(button, prefab == selectedPrefab);
		}

		private static void SetSelected(VisualElement element, bool selected)
		{
			element.EnableInClassList("selected", selected);
		}

		private static T Require<T>(VisualElement root, string name)
			where T : VisualElement
		{
			T element = root.Q<T>(name);
			if (element == null)
				throw new InvalidOperationException(
					$"Required UI Toolkit element '{name}' ({typeof(T).Name}) was not found.");

			return element;
		}
	}
}
