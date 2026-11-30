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
	/// or still needed by the chosen match settings. Pressing an entry arms that object for placing.
	/// </summary>
	public sealed class MatchObjectsBinder : IDisposable
	{
		public const string PageName = "match-objects-page";
		public const string EntryUssClassName = "match-object";
		public const string PlacedUssClassName = "match-object--placed";
		public const string NeededUssClassName = "match-object--needed";
		public const string ArmedUssClassName = "match-object--armed";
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

		public Button StartButton { get; }
		/// <summary>Removes the placed object the player aims at. Shown only where the style sheet says deleting needs a button.</summary>
		public Button DeleteButton { get; }

		/// <summary>Armed when setup begins: the red base, or the first entry without one.</summary>
		public MapObject DefaultObject { get; private set; }

		/// <param name="objectPressed">The player pressed a base's or flag's entry.</param>
		public MatchObjectsBinder(NavPage page, MapObjectDatabase database, Action<MapObject> objectPressed)
		{
			recognizingSpaceLabel = Require<FlashingLabel>(page, "recognizing-space-label");
			rows = Require<VisualElement>(page, "match-object-rows");
			StartButton = Require<Button>(page, "start-match-button");
			DeleteButton = Require<Button>(page, "delete-object-button");

			rows.Clear();
			// every needed marker pulses together
			pulse = rows.schedule.Execute(() => rows.ToggleInClassList(PulseLowUssClassName)).Every(PulseHalfPeriodMs);
			if (database == null) return;
			bool defaultIsTheRedBase = false;
			foreach (MapObjectDatabase.Category category in database.Categories)
				foreach (MapObjectDatabase.Entry listed in category.Objects)
				{
					MapObject prefab = listed.Prefab;
					if (prefab == null || !listed.OfferedInPalette(false)) continue;
					bool isBase = prefab.GetComponent<TeamBase>() != null;
					if (!isBase && prefab.GetComponent<TeamFlag>() == null) continue;

					Button button = new() { name = "match-object-" + prefab.PrefabId };
					button.clickable = new PressClickable(() => objectPressed(prefab));
					button.AddToClassList(EntryUssClassName);
					VisualElement icon = new() { pickingMode = PickingMode.Ignore };
					icon.AddToClassList(EntryUssClassName + "__icon");
					if (listed.Icon != null) icon.style.backgroundImage = new StyleBackground(listed.Icon);
					TeamOwner owner = prefab.GetComponentInChildren<TeamOwner>(true);
					if (owner != null && owner.Team != 0) icon.style.unityBackgroundImageTintColor = Teams.Colors[owner.Team];
					button.Add(icon);
					button.tooltip = listed.DisplayName;
					VisualElement state = new() { pickingMode = PickingMode.Ignore };
					state.AddToClassList(EntryUssClassName + "__state");
					icon.Add(state);
					rows.Add(button);
					entries.Add(new Entry(prefab, button, isBase));
					bool isRedBase = isBase && owner != null && owner.Team == Teams.Red;
					if (DefaultObject == null || isRedBase && !defaultIsTheRedBase)
					{
						DefaultObject = prefab;
						defaultIsTheRedBase = isRedBase;
					}
				}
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
