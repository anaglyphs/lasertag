using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Maps;
using Anaglyph.Menu;
using KeyCode = UnityEngine.KeyCode;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>
	/// Saved space and map entries: pressing the main button loads the entry. While a mouse or controller ray is over
	/// the entry, edit and delete show beside the main button. On touch screens, the current entry shows edit,
	/// and swiping an entry left reveals delete. An entry that can be renamed swaps its main button for a text
	/// field while it is being renamed.
	/// </summary>
	public sealed class CatalogRows
	{
		public const string RowUssClassName = "catalog-row";
		public const string UnloadableUssClassName = RowUssClassName + "--unloadable";
		public const string HoveredUssClassName = RowUssClassName + "--hovered";
		public const string CurrentUssClassName = RowUssClassName + "--current";
		public const string RenamingUssClassName = RowUssClassName + "--renaming";
		public const string ConfirmDeleteUssClassName = "catalog-confirm-delete";

		public const string MapKind = "map";
		public const string SpaceKind = "space";

		public const float SwipedOpenDeleteWidth = 80;

		public struct Entry
		{
			/// <summary>Names the row's elements ("map-row-button") and its modifier class ("catalog-row--map").</summary>
			public string Kind;
			public string Id, Name;
			/// <summary>Shown beside the name; null shows nothing.</summary>
			public string Status;
			public bool Current;
			public string LoadBlocker, EditBlocker, DeleteBlocker;
			public string EditTooltip, DeleteTooltip;
			public Action Load, Edit, Delete;
			/// <summary>The first press of delete asks for a second one in the row itself.</summary>
			public bool ConfirmsDeleteInRow;
			/// <summary>Takes the name typed while the entry is being renamed. Null for entries that are not renamed in the row.</summary>
			public Func<string, bool> Rename;
			public int MaxNameLength;
		}

		private readonly Action rebuild;
		private string armedDeleteKey;
		private string swipedOpenKey;
		private string renamingKey;
		private string renameDraft;
		private TextField renameField;

		/// <param name="rebuild">Builds the rows again. Entries can only be renamed with it.</param>
		public CatalogRows(Action rebuild = null) => this.rebuild = rebuild;

		private static string Key(string kind, string id) => kind + ":" + id;

		public static Entry ForMap(Map map, bool loaded, SpaceManager manager, Action editMap)
		{
			string id = map.id;
			string unavailable = MenuCopy.Get("Map", "maps.unavailable");
			string loadBlocker = manager == null ? unavailable : manager.LoadMapBlocker(id);
			return new Entry
			{
				Kind = MapKind, Id = id, Name = map.name, Current = loaded,
				Status = loaded ? MenuCopy.Get("Map", manager != null && manager.IsChangingMap ? "maps.loading" : "maps.loaded") : null,
				LoadBlocker = loadBlocker,
				Load = () => SpaceManager.Instance?.LoadMap(id),
				EditTooltip = MenuCopy.Get("Map", "maps.edit"),
				EditBlocker = editMap == null ? unavailable : loaded ? null : loadBlocker,
				Edit = () => LoadAndEdit(id, editMap),
				DeleteTooltip = MenuCopy.Get("Map", "maps.delete"),
				DeleteBlocker = manager == null ? unavailable : manager.DeleteMapBlocker(id),
				Delete = () => SpaceManager.Instance?.DeleteMap(id),
				ConfirmsDeleteInRow = true,
			};
		}

		public VisualElement Build(Entry entry)
		{
			string key = Key(entry.Kind, entry.Id);
			bool renaming = renamingKey == key && entry.Rename != null && entry.EditBlocker == null;
			if (renamingKey == key && !renaming) ForgetRename();

			VisualElement row = new() { name = entry.Kind + "-row", userData = entry.Id };
			row.AddToClassList(RowUssClassName);
			row.AddToClassList(RowUssClassName + "--" + entry.Kind);
			row.EnableInClassList(UnloadableUssClassName, !entry.Current && entry.LoadBlocker != null);
			row.EnableInClassList(CurrentUssClassName, entry.Current);
			row.EnableInClassList(RenamingUssClassName, renaming);
			row.Add(renaming ? RenameField(entry) : LoadButton(entry));

			Button edit = RowAction($"edit-{entry.Kind}-button", "catalog-edit", "pencil", entry.EditTooltip, entry.Edit);
			SetBlocker(edit, entry.EditBlocker, entry.EditTooltip);
			row.Add(edit);

			Button delete = null;
			delete = RowAction($"delete-{entry.Kind}-button", "catalog-delete", "trash", entry.DeleteTooltip, () => Delete(entry, delete));
			delete.AddToClassList("destructive");
			SetBlocker(delete, entry.DeleteBlocker, entry.DeleteTooltip);
			ShowDeleteArmed(delete, armedDeleteKey == key);
			row.Add(delete);
			if (delete.enabledSelf && !renaming) AddSwipeToDelete(row, delete, entry);

			TrackHover(row, HoveredUssClassName, onUnhovered: () => Disarm(key, delete));
			return row;
		}

		private static Button LoadButton(Entry entry)
		{
			Button load = new() { clickable = new PressClickable(entry.Load), name = entry.Kind + "-row-button" };
			load.tooltip = entry.Current ? entry.Name : entry.LoadBlocker ?? entry.Name;
			load.AddToClassList("map-row");
			load.EnableInClassList("option--selected", entry.Current);
			Label label = new(entry.Name) { pickingMode = PickingMode.Ignore }; label.AddToClassList("catalog-row-name"); load.Add(label);
			if (entry.Status != null)
			{
				Label status = new(entry.Status) { pickingMode = PickingMode.Ignore };
				status.AddToClassList("catalog-row-status"); load.Add(status);
			}
			return load;
		}

		// ------- renaming --------------------------------------------

		/// <summary>The entry's main button becomes a text field holding its name, until the field loses focus.</summary>
		public void BeginRename(string kind, string id)
		{
			if (rebuild == null) return;
			renamingKey = Key(kind, id);
			renameDraft = null;
			renameField = null;
			rebuild();
		}

		/// <summary>Before the rows are cleared: the field going away with them must not take its text as a finished name.</summary>
		public void BeginRebuild() => renameField = null;

		public void ForgetRename()
		{
			renamingKey = null;
			renameDraft = null;
			renameField = null;
		}

		private TextField RenameField(Entry entry)
		{
			bool justBegan = renameDraft == null;
			TextField field = new() { name = entry.Kind + "-name-field", maxLength = entry.MaxNameLength, selectAllOnFocus = justBegan };
			field.AddToClassList("catalog-rename-field");
			field.SetValueWithoutNotify(renameDraft ?? entry.Name);
			renameDraft = field.value;
			renameField = field;

			field.RegisterValueChangedCallback(change => { if (field == renameField) renameDraft = change.newValue; });
			field.RegisterCallback<FocusOutEvent>(_ => { if (field == renameField) EndRename(entry, commit: true); });
			field.RegisterCallback<KeyDownEvent>(key =>
			{
				if (field != renameField) return;
				if (key.keyCode is KeyCode.Return or KeyCode.KeypadEnter) EndRename(entry, commit: true);
				else if (key.keyCode == KeyCode.Escape) EndRename(entry, commit: false);
			}, TrickleDown.TrickleDown);
			field.RegisterCallback<AttachToPanelEvent>(_ => field.schedule.Execute(() =>
			{
				if (field != renameField) return;
				field.Focus();
				// typing carries on where it was when the rows were built again under it
				if (!justBegan) field.SelectRange(field.value.Length, field.value.Length);
			}));
			return field;
		}

		private void EndRename(Entry entry, bool commit)
		{
			string typed = renameDraft;
			ForgetRename();
			if (commit && !string.IsNullOrWhiteSpace(typed) && typed != entry.Name) entry.Rename(typed);
			rebuild();
		}

		// ------- deleting --------------------------------------------

		private void AddSwipeToDelete(VisualElement row, Button delete, Entry entry)
		{
			string key = Key(entry.Kind, entry.Id);
			SwipeToReveal swipe = new(delete, SwipedOpenDeleteWidth, () => DeleteNow(entry), open =>
			{
				if (open) swipedOpenKey = key;
				else if (swipedOpenKey == key) swipedOpenKey = null;
			});
			row.AddManipulator(swipe);
			if (swipedOpenKey == key) swipe.Open();
		}

		private void Delete(Entry entry, Button delete)
		{
			string key = Key(entry.Kind, entry.Id);
			if (entry.ConfirmsDeleteInRow && armedDeleteKey != key && swipedOpenKey != key)
			{
				armedDeleteKey = key;
				ShowDeleteArmed(delete, true);
				return;
			}
			DeleteNow(entry);
		}

		private void DeleteNow(Entry entry)
		{
			armedDeleteKey = null;
			swipedOpenKey = null;
			entry.Delete();
		}

		private void Disarm(string key, Button delete)
		{
			if (armedDeleteKey != key) return;
			armedDeleteKey = null;
			ShowDeleteArmed(delete, false);
		}

		private static void ShowDeleteArmed(Button delete, bool armed)
		{
			delete.EnableInClassList(ConfirmDeleteUssClassName, armed);
			delete.text = armed ? MenuCopy.Get("Map", "maps.confirm-delete") : "";
		}

		// ------- shared pieces ---------------------------------------

		/// <summary>
		/// The entry counts as hovered while any mouse or ray is inside it, so one leaving cannot hide what another is over.
		/// Touches are not hovering.
		/// </summary>
		public static void TrackHover(VisualElement row, string hoveredUssClassName, Action onUnhovered = null)
		{
			HashSet<int> pointersInside = new();
			row.RegisterCallback<PointerEnterEvent>(enter =>
			{
				if (enter.target != row || enter.pointerType == PointerType.touch || !pointersInside.Add(enter.pointerId)) return;
				row.AddToClassList(hoveredUssClassName);
			});
			row.RegisterCallback<PointerLeaveEvent>(leave =>
			{
				if (leave.target != row || !pointersInside.Remove(leave.pointerId) || pointersInside.Count > 0) return;
				row.RemoveFromClassList(hoveredUssClassName);
				onUnhovered?.Invoke();
			});
		}

		private static void LoadAndEdit(string id, Action editMap)
		{
			SpaceManager manager = SpaceManager.Instance;
			if (manager == null) return;
			if (manager.Map?.id != id && !manager.LoadMap(id)) return;
			editMap?.Invoke();
		}

		/// <summary>Creates a map in the shown space and opens it for editing.</summary>
		public static Button NewMapButton(SpaceManager manager, Action editMap)
		{
			Button button = new() { clickable = new PressClickable(() => { if (SpaceManager.Instance?.NewMap() == true) editMap?.Invoke(); }), name = "new-map-button", text = "+" };
			button.AddToClassList("catalog-new-map");
			SetBlocker(button, manager == null ? MenuCopy.Get("Map", "maps.unavailable") : manager.NewMapBlocker(), MenuCopy.Get("Map", "GameMapsPage.new-map-button.text"));
			return button;
		}

		private static Button RowAction(string name, string className, string glyph, string tooltip, Action action)
		{
			IconButton button = new(glyph) { clickable = new PressClickable(action), name = name, tooltip = tooltip };
			button.AddToClassList("catalog-row-action");
			button.AddToClassList(className);
			return button;
		}

		/// <summary>Disables the button while blocked, with the blocker as its tooltip.</summary>
		public static void SetBlocker(Button button, string blocker, string availableTooltip = "")
		{
			button.tooltip = blocker ?? availableTooltip;
			button.SetEnabled(blocker == null);
		}
	}
}
