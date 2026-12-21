using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.MapEditor;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Menu;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;
using TeamBase = Anaglyph.LaserTag.Objects.Gameplay.Base.Base;
using TeamFlag = Anaglyph.LaserTag.Objects.Gameplay.Flag.Flag;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>
	/// The map setup page, a checklist that is also the palette: one entry per base and flag, marked placed
	/// or still needed by the chosen match settings, then one for walls. Pressing an entry arms it.
	/// </summary>
	public sealed class MatchObjectsBinder : IDisposable
	{
		public const string PageName = "match-objects-page";
		public const string EntryUssClassName = "match-object";
		public const string PlacedUssClassName = "match-object--placed";
		public const string NeededUssClassName = "match-object--needed";
		public const string ArmedUssClassName = "match-object--armed";
		public const string BaseUssClassName = "match-object--base";
		public const string FlagUssClassName = "match-object--flag";
		public const string WallsUssClassName = "match-object--walls";
		public const string WallsEntryName = "match-object-walls";
		public const string PulseLowUssClassName = "match-object-rows--pulse-low";
		private const int PulseHalfPeriodMs = 500;

		private readonly struct Entry
		{
			public readonly MapObject prefab;
			public readonly Button button;
			public readonly bool isBase;
			public Entry(MapObject prefab, Button button, bool isBase) { this.prefab = prefab; this.button = button; this.isBase = isBase; }
		}

		private readonly FlashingLabel recognizingSpaceLabel;
		private readonly VisualElement rows;
		private readonly List<Entry> entries = new();
		private readonly IVisualElementScheduledItem pulse;
		private readonly Button wallsEntry;

		public Button StartButton { get; }

		/// <summary>Armed when setup begins: the red base, or the first entry without one.</summary>
		public MapObject DefaultObject { get; private set; }

		/// <param name="objectPressed">The player pressed a base's or flag's entry.</param>
		/// <param name="wallsPressed">The player pressed the walls entry.</param>
		public MatchObjectsBinder(NavPage page, MapObjectDatabase database, Action<MapObject> objectPressed, Action wallsPressed)
		{
			recognizingSpaceLabel = Require<FlashingLabel>(page, "recognizing-space-label");
			rows = Require<VisualElement>(page, "match-object-rows");
			StartButton = Require<Button>(page, "start-match-button");

			rows.Clear();
			// every needed marker pulses together
			pulse = rows.schedule.Execute(() => rows.ToggleInClassList(PulseLowUssClassName)).Every(PulseHalfPeriodMs);
			wallsEntry = MakeEntry(WallsEntryName, WallsUssClassName, MenuCopy.Get("GameMenu", "match-objects.walls"), wallsPressed, out _);
			if (database == null)
			{
				rows.Add(wallsEntry);
				return;
			}
			bool defaultIsTheRedBase = false;
			foreach (MapObjectDatabase.Category category in database.Categories)
				foreach (MapObjectDatabase.Entry listed in category.Objects)
				{
					MapObject prefab = listed.Prefab;
					if (prefab == null || !listed.OfferedInPalette(false)) continue;
					bool isBase = prefab.GetComponent<TeamBase>() != null;
					if (!isBase && prefab.GetComponent<TeamFlag>() == null) continue;

					Button button = MakeEntry("match-object-" + prefab.PrefabId, isBase ? BaseUssClassName : FlagUssClassName,
						listed.DisplayName, () => objectPressed(prefab), out VisualElement icon);
					if (listed.Icon != null) icon.style.backgroundImage = new StyleBackground(listed.Icon);
					TeamOwner owner = prefab.GetComponentInChildren<TeamOwner>(true);
					if (owner != null && owner.Team != 0) icon.style.unityBackgroundImageTintColor = Teams.Colors[owner.Team];
					rows.Add(button);
					entries.Add(new Entry(prefab, button, isBase));
					bool isRedBase = isBase && owner != null && owner.Team == Teams.Red;
					if (DefaultObject == null || isRedBase && !defaultIsTheRedBase)
					{
						DefaultObject = prefab;
						defaultIsTheRedBase = isRedBase;
					}
				}
			rows.Add(wallsEntry);
		}

		// the icon comes from the database for objects, and from the style sheet for walls
		private static Button MakeEntry(string name, string kindClassName, string tooltip, Action pressed, out VisualElement icon)
		{
			Button button = new() { name = name, tooltip = tooltip };
			button.clickable = new PressClickable(pressed);
			button.AddToClassList(EntryUssClassName);
			button.AddToClassList(kindClassName);
			icon = new VisualElement { pickingMode = PickingMode.Ignore };
			icon.AddToClassList(EntryUssClassName + "__icon");
			button.Add(icon);
			VisualElement state = new() { pickingMode = PickingMode.Ignore };
			state.AddToClassList(EntryUssClassName + "__state");
			icon.Add(state);
			return button;
		}

		public void Dispose() => pulse.Pause();

		/// <summary>Marks what is placed, needed and armed. True when a match with these settings can start.</summary>
		public bool Refresh(MatchSettings settings)
		{
			SpaceManager spaces = SpaceManager.Instance;
			bool recognizingSpace = spaces != null && spaces.Space == null;
			SetShown(recognizingSpaceLabel, recognizingSpace);
			recognizingSpaceLabel.Flashing = recognizingSpace;
			SetShown(rows, !recognizingSpace);

			MissingMatchObjects missing = MapRequirements.MissingFor(settings);
			bool editing = MapEditor.MapEditor.IsActive && MapEditorTool.CurrentMode == MapEditorTool.Mode.Place;
			wallsEntry.EnableInClassList(ArmedUssClassName, MapEditor.MapEditor.IsActive && MapEditorTool.CurrentMode == MapEditorTool.Mode.Wall);
			foreach (Entry entry in entries)
			{
				bool placed = IsPlaced(entry.prefab);
				bool needed = !placed && missing.HasFlag(entry.isBase ? MissingMatchObjects.BothTeamBases : MissingMatchObjects.BothTeamFlags);
				entry.button.EnableInClassList(PlacedUssClassName, placed);
				entry.button.EnableInClassList(NeededUssClassName, needed);
				entry.button.EnableInClassList(ArmedUssClassName, editing && MapEditorTool.SelectedObject == entry.prefab);
			}

			bool canStart = missing == MissingMatchObjects.None;
			StartButton.SetEnabled(canStart);
			return canStart;
		}

		private static bool IsPlaced(MapObject prefab)
		{
			foreach (MapObject placed in MapObject.All)
				if (placed && placed.PrefabId == prefab.PrefabId) return true;
			return false;
		}

		private static void SetShown(VisualElement element, bool shown) =>
			element.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
	}
}
