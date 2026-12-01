using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Matches;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;
using Space = Anaglyph.LaserTag.Maps.Space;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Every space saved to this device with its maps, whether or not it belongs to this room. A space is saved once objects are placed in one of its maps.</summary>
	public sealed class MapPickerBinder : IDisposable
	{
		public const string SpaceRowUssClassName = "catalog-space-row";
		public const string SpaceRowHoveredUssClassName = "catalog-space-row--hovered";
		public const string ActiveSpaceRowUssClassName = "catalog-space-row--active";

		private readonly bool operatorMode;
		private readonly MapRows mapRows = new();
		private bool bound;
		private Button newSpaceButton;
		private ScrollView mapList;
		private Action editMap, editSpace;
		private AlertPresenter alerts;
		private Alert deleteSpaceAlert;
		private string deleteSpaceId;

		public MapPickerBinder(bool operatorMode) => this.operatorMode = operatorMode;

		/// <param name="alerts">Asks before deleting a space; without it spaces cannot be deleted.</param>
		public void Bind(VisualElement root, Action editMap, Action editSpace, AlertPresenter alerts = null)
		{
			Dispose();
			this.editMap = editMap; this.editSpace = editSpace;
			this.alerts = alerts;
			root.MakeButtonsActOnPress();
			newSpaceButton = Require<Button>(root, "new-space-button");
			mapList = Require<ScrollView>(root, "map-list");
			newSpaceButton.style.display = operatorMode ? DisplayStyle.Flex : DisplayStyle.None;
			bound = true;
			newSpaceButton.clicked += OnNewSpace;
			MenuCopy.Changed += Rebuild;
			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			SpaceManager.SpaceChanged += Rebuild;
			SpaceManager.MapChanged += Rebuild;
			SpaceManager.SpacesChanged += Rebuild;
			MatchReferee.StateChanged += OnMatchStateChanged;
			Rebuild();
		}

		public void Dispose()
		{
			if (!bound) return;
			bound = false;
			MenuCopy.Changed -= Rebuild;
			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			SpaceManager.SpaceChanged -= Rebuild;
			SpaceManager.MapChanged -= Rebuild;
			SpaceManager.SpacesChanged -= Rebuild;
			MatchReferee.StateChanged -= OnMatchStateChanged;
			newSpaceButton.clicked -= OnNewSpace;
			mapList.Clear();
			mapList = null; newSpaceButton = null;
			editMap = editSpace = null;
			HideSpaceDeletion();
			alerts = null;
		}

		private void EditSpace(string id)
		{
			if (SpaceManager.Instance?.LoadSpace(id) == true) editSpace?.Invoke();
		}
		private void OnNewSpace()
		{
			if (operatorMode && SpaceManager.Instance?.NewSpace() == true) editSpace?.Invoke();
		}
		private void OnMatchStateChanged(MatchState _) => Rebuild();
		private void OnNetcodeStateChanged(NetcodeState _) => Rebuild();

		private static Space FindSpace(SpaceManager manager, string id)
		{
			if (manager == null || id == null) return null;
			foreach (Space space in manager.Spaces) if (space.id == id) return space;
			return null;
		}

		private void RequestSpaceDeletion(string id)
		{
			SpaceManager manager = SpaceManager.Instance;
			Space space = FindSpace(manager, id);
			if (alerts == null || space == null || manager.DeleteSpaceBlocker(id) != null) return;
			HideSpaceDeletion();
			deleteSpaceId = id;
			deleteSpaceAlert = new Alert
			{
				Title = MenuCopy.String("Map", "space.delete-title", space.name),
				Body = MenuCopy.String("Map", "space.delete-details"),
				PrimaryText = MenuCopy.String("Map", "space.delete"),
				PrimaryIsDestructive = true,
				Primary = () => ConfirmSpaceDeletion(id),
				SecondaryText = MenuCopy.String("Map", "space.cancel-delete"),
				UserDismissible = true
			};
			alerts.Show(deleteSpaceAlert);
		}
		private void ConfirmSpaceDeletion(string id)
		{
			deleteSpaceAlert = null;
			SpaceManager manager = SpaceManager.Instance;
			Space space = FindSpace(manager, id);
			if (space == null) return;
			string blocker = manager.DeleteSpaceBlocker(id);
			if (blocker != null)
				alerts?.Show(MenuAlerts.Error(MenuCopy.String("Map", "space.delete-title", space.name), blocker));
			else
				manager.DeleteSpace(id);
		}
		private void HideSpaceDeletion()
		{
			alerts?.Hide(deleteSpaceAlert);
			deleteSpaceAlert = null;
		}
		private void HideSpaceDeletionOfMissingSpace()
		{
			if (deleteSpaceAlert != null && FindSpace(SpaceManager.Instance, deleteSpaceId) == null) HideSpaceDeletion();
		}

		private VisualElement BuildSpaceRow(Space space, bool active, SpaceManager manager)
		{
			string unavailable = MenuCopy.Get("Map", "maps.unavailable");
			string loadBlocker = manager == null ? unavailable : manager.LoadSpaceBlocker(space.id);
			VisualElement row = new() { name = "space-row" };
			row.AddToClassList(SpaceRowUssClassName);
			row.EnableInClassList(ActiveSpaceRowUssClassName, active);

			Button load = new() { clickable = new PressClickable(() => SpaceManager.Instance?.LoadSpace(space.id)), name = "load-space-button", tooltip = active ? space.name : loadBlocker ?? space.name };
			load.AddToClassList("map-row");
			load.EnableInClassList("option--selected", active);
			Label title = new(space.name) { pickingMode = PickingMode.Ignore }; title.AddToClassList("catalog-space-name"); load.Add(title);
			Label status = new(MenuCopy.Get("Map", active ? "space.active" : "space.presence." + (manager?.GetSpacePresence(space.id) ?? MapPresence.Unknown))) { pickingMode = PickingMode.Ignore };
			status.AddToClassList("catalog-row-status"); load.Add(status);
			row.Add(load);

			Button edit = MapRows.IconButton("edit-space-button", "catalog-edit", MenuCopy.Get("Map", "space.edit"), () => EditSpace(space.id));
			MapRows.SetBlocker(edit, editSpace == null ? unavailable : active ? null : loadBlocker, edit.tooltip);
			row.Add(edit);

			Button delete = MapRows.IconButton("delete-space-button", "catalog-delete", MenuCopy.Get("Map", "space.delete"), () => RequestSpaceDeletion(space.id));
			delete.AddToClassList("destructive");
			MapRows.SetBlocker(delete, manager == null || alerts == null ? unavailable : manager.DeleteSpaceBlocker(space.id), delete.tooltip);
			row.Add(delete);
			if (delete.enabledSelf) row.AddManipulator(new SwipeToReveal(delete, MapRows.SwipedOpenDeleteWidth, () => RequestSpaceDeletion(space.id)));

			MapRows.TrackHover(row, SpaceRowHoveredUssClassName);
			return row;
		}

		private void Rebuild()
		{
			if (!bound) return;
			HideSpaceDeletionOfMissingSpace();
			SpaceManager manager = SpaceManager.Instance;
			Map currentMap = manager?.Map;
			Space currentSpace = manager?.Space;
			List<Space> spaces = manager != null ? new List<Space>(manager.Spaces) : new List<Space>();

			mapList.Clear();
			if (spaces.Count == 0)
			{
				Label empty = new(MenuCopy.Get("Map", operatorMode ? "maps.empty-operator" : currentSpace == null ? "space.searching" : "maps.empty")) { name = "catalog-empty" };
				empty.AddToClassList("body-copy"); mapList.Add(empty);
			}
			foreach (Space space in spaces)
			{
				bool active = space == currentSpace;
				VisualElement group = new() { name = "space-" + space.id, userData = space.id };
				group.AddToClassList("catalog-space");
				group.Add(BuildSpaceRow(space, active, manager));
				VisualElement children = new(); children.AddToClassList("catalog-maps"); group.Add(children);
				List<Map> maps = new(space.maps);
				maps.Sort((a, b) => b.lastUsed.CompareTo(a.lastUsed));
				foreach (Map map in maps) children.Add(mapRows.Build(map, map == currentMap, manager, editMap));
				if (active) children.Add(MapRows.NewMapButton(manager, editMap));
				mapList.Add(group);
			}
			mapList.MakeButtonsActOnPress();
			newSpaceButton.text = MenuCopy.Get("Map", "space.new");
			MapRows.SetBlocker(newSpaceButton, manager == null ? MenuCopy.Get("Map", "maps.unavailable") : manager.NewSpaceBlocker());
		}
	}
}
