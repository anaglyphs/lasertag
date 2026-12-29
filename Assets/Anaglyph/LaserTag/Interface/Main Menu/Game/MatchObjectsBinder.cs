using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.MapEditor;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Menu;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;
using TeamBase = Anaglyph.LaserTag.Objects.Gameplay.Base.Base;
using TeamFlag = Anaglyph.LaserTag.Objects.Gameplay.Flag.Flag;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>
	/// The map setup page, a checklist that is also the palette: one entry per base and flag, marked placed
	/// or still needed by the chosen match settings, then one per wall height. Pressing an entry arms it.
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
		public const string WallsEntryName = "match-object-walls";
		public const string ShortWallsEntryName = "match-object-short-walls";
		private const string WallPairUssClassName = "match-object-pair--walls";
		private const int PulseHalfPeriodMs = 500;

		private readonly struct Entry
		{
			public readonly MapObject prefab;
			public readonly Button button;
			public readonly VisualElement indicator;
			public readonly bool isBase;

			public Entry(MapObject prefab, Button button, bool isBase)
			{
				this.prefab = prefab;
				this.button = button;
				indicator = button.Q(className: "match-object__state");
				this.isBase = isBase;
			}
		}

		private readonly UIEventBindings bindings = new();
		private readonly FlashingLabel recognizingSpaceLabel;
		private readonly VisualElement rows;
		private readonly List<Entry> entries = new();
		private readonly IVisualElementScheduledItem pulse;
		private bool hasNeededObjects;
		private bool dimmed;
		private readonly (Button button, float height)[] wallEntries;

		public Button StartButton { get; }

		/// <summary>Setup opens on the first missing piece in reading order, or the red base on a complete map.</summary>
		public MapObject DefaultObject { get; private set; }

		/// <param name="objectPressed">The player pressed a base's or flag's entry.</param>
		/// <param name="wallsPressed">The player pressed the entry for walls of this height.</param>
		public MatchObjectsBinder(NavPage page, MapObjectDatabase database, Action<MapObject> objectPressed, Action<float> wallsPressed)
		{
			recognizingSpaceLabel = Require<FlashingLabel>(page, "recognizing-space-label");
			rows = Require<VisualElement>(page, "match-object-rows");
			StartButton = Require<Button>(page, "start-match-button");

			pulse = rows.schedule.Execute(() => SetDimmed(!dimmed)).Every(PulseHalfPeriodMs);
			pulse.Pause();
			rows.RegisterCallback<GeometryChangedEvent>(HandleRowsResized);
			wallEntries = new[]
			{
				(Require<Button>(rows, WallsEntryName), MapWalls.DefaultHeight),
				(Require<Button>(rows, ShortWallsEntryName), MapWalls.ShortHeight),
			};
			foreach ((Button button, float height) in wallEntries) bindings.Click(button, () => wallsPressed(height));

			foreach (VisualElement pair in rows.Query(className: "match-object-pair").ToList())
			{
				if (pair.ClassListContains(WallPairUssClassName)) continue;
				int previousCount = entries.Count;
				foreach (Button button in pair.Query<Button>(className: EntryUssClassName).ToList())
				{
					bool isBase = button.ClassListContains(BaseUssClassName);
					bool red = button.ClassListContains("match-object--red");
					MapObjectDatabase.Entry listed = FindObject(database, isBase, red);
					SetShown(button, listed != null);
					if (listed == null) continue;

					MapObject prefab = listed.Prefab;
					button.name = "match-object-" + prefab.PrefabId;
					button.tooltip = listed.DisplayName;
					VisualElement icon = button.Q(className: "match-object__icon");
					icon.style.backgroundImage = listed.Icon != null ? new StyleBackground(listed.Icon) : StyleKeyword.Null;
					bindings.Click(button, () => objectPressed(prefab));
					entries.Add(new Entry(prefab, button, isBase));
				}
				SetShown(pair, entries.Count > previousCount);
			}
			MapEditorTool.ModeChanged += HandleModeChanged;
		}

		private static MapObjectDatabase.Entry FindObject(MapObjectDatabase database, bool isBase, bool red)
		{
			if (database == null) return null;
			foreach (MapObjectDatabase.Category category in database.Categories)
				foreach (MapObjectDatabase.Entry listed in category.Objects)
				{
					MapObject prefab = listed.Prefab;
					if (prefab == null || !listed.OfferedInPalette(false)) continue;
					if (isBase ? prefab.GetComponent<TeamBase>() == null : prefab.GetComponent<TeamFlag>() == null) continue;
					TeamOwner owner = prefab.GetComponentInChildren<TeamOwner>(true);
					if (owner != null && owner.Team == (red ? Teams.Red : Teams.Blue)) return listed;
				}
			return null;
		}

		public void Dispose()
		{
			bindings.Dispose();
			MapEditorTool.ModeChanged -= HandleModeChanged;
			recognizingSpaceLabel.Flashing = false;
			rows.UnregisterCallback<GeometryChangedEvent>(HandleRowsResized);
			pulse.Pause();
			SetDimmed(false);
		}

		private void HandleRowsResized(GeometryChangedEvent _) => UpdatePulse();

		private void UpdatePulse()
		{
			bool visible = rows.layout.width > 0 && rows.layout.height > 0;
			bool shouldPulse = hasNeededObjects && visible;
			if (shouldPulse && !pulse.isActive) pulse.ExecuteLater(PulseHalfPeriodMs);
			if (!shouldPulse) pulse.Pause();
			SetDimmed(shouldPulse && dimmed);
		}

		private void SetDimmed(bool value)
		{
			dimmed = value;
			foreach (Entry entry in entries)
				entry.indicator.style.opacity = dimmed && entry.button.ClassListContains(NeededUssClassName) ? .5f : 1;
		}

		private void HandleModeChanged(MapEditorTool.Mode mode)
		{
			bool placing = MapEditor.MapEditor.IsActive && mode == MapEditorTool.Mode.Place;
			bool drawingWalls = MapEditor.MapEditor.IsActive && mode == MapEditorTool.Mode.Wall;
			foreach (Entry entry in entries)
				entry.button.EnableInClassList(ArmedUssClassName, placing && MapEditorTool.SelectedObject == entry.prefab);
			foreach ((Button button, float height) in wallEntries)
				button.EnableInClassList(ArmedUssClassName, drawingWalls && Mathf.Approximately(MapEditorTool.WallHeight, height));
		}

		public void RefreshWalls()
		{
			Map map = SpaceManager.Instance?.Map;
			foreach ((Button button, float height) in wallEntries)
				button.EnableInClassList(PlacedUssClassName, HasWallAtHeight(map, height));
		}

		private static bool HasWallAtHeight(Map map, float height)
		{
			if (map == null) return false;
			foreach (WallSegment segment in map.wallSegments)
				if (Mathf.Approximately(segment.height, height)) return true;
			return false;
		}

		/// <summary>Marks what is placed, needed and armed. True when a match with these settings can start.</summary>
		public bool Refresh(MatchSettings settings)
		{
			SpaceManager spaces = SpaceManager.Instance;
			bool recognizingSpace = spaces != null && spaces.Space == null;
			SetShown(recognizingSpaceLabel, recognizingSpace);
			recognizingSpaceLabel.Flashing = recognizingSpace;
			SetShown(rows, !recognizingSpace);

			MissingMatchObjects missing = MapRequirements.MissingFor(settings);
			HandleModeChanged(MapEditorTool.CurrentMode);
			RefreshWalls();
			DefaultObject = null;
			foreach (Entry entry in entries)
			{
				bool placed = IsPlaced(entry.prefab);
				bool needed = !placed && missing.HasFlag(entry.isBase ? MissingMatchObjects.BothTeamBases : MissingMatchObjects.BothTeamFlags);
				if (needed && DefaultObject == null) DefaultObject = entry.prefab;
				entry.button.EnableInClassList(PlacedUssClassName, placed);
				entry.button.EnableInClassList(NeededUssClassName, needed);
			}

			hasNeededObjects = !recognizingSpace && DefaultObject != null;
			UpdatePulse();
			if (DefaultObject == null && entries.Count > 0) DefaultObject = entries[0].prefab;
			bool canStart = !recognizingSpace && missing == MissingMatchObjects.None;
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
