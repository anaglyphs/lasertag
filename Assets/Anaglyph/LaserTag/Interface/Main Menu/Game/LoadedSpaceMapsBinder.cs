using System;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Matches;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>The loaded space's maps, or a notice while the headset recognizes which space it is in.</summary>
	public sealed class LoadedSpaceMapsBinder : IDisposable
	{
		private readonly ScrollView mapList;
		private readonly FlashingLabel recognizingLabel;
		private readonly Action editMap;
		private readonly CatalogRows rows = new();

		public LoadedSpaceMapsBinder(VisualElement section, Action editMap)
		{
			this.editMap = editMap;
			mapList = Require<ScrollView>(section, "map-list");
			recognizingLabel = Require<FlashingLabel>(section, "recognizing-space-label");
			MenuCopy.Changed += Rebuild;
			SpaceManager.SpaceChanged += Rebuild;
			SpaceManager.MapChanged += Rebuild;
			SpaceManager.SpacesChanged += Rebuild;
			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			MatchReferee.StateChanged += OnMatchStateChanged;
			Rebuild();
		}

		public void Dispose()
		{
			MenuCopy.Changed -= Rebuild;
			SpaceManager.SpaceChanged -= Rebuild;
			SpaceManager.MapChanged -= Rebuild;
			SpaceManager.SpacesChanged -= Rebuild;
			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			MatchReferee.StateChanged -= OnMatchStateChanged;
			recognizingLabel.Flashing = false;
			mapList.Clear();
		}

		private void OnNetcodeStateChanged(NetcodeState _) => Rebuild();
		private void OnMatchStateChanged(MatchState _) => Rebuild();

		private void Rebuild()
		{
			SpaceManager manager = SpaceManager.Instance;
			Space space = manager?.Space;
			bool recognizing = space == null;
			recognizingLabel.style.display = recognizing ? DisplayStyle.Flex : DisplayStyle.None;
			recognizingLabel.Flashing = recognizing;
			mapList.style.display = recognizing ? DisplayStyle.None : DisplayStyle.Flex;
			mapList.Clear();
			if (recognizing) return;

			foreach (Map map in space.maps) mapList.Add(rows.Build(CatalogRows.ForMap(map, map == manager.Map, manager, editMap)));
			mapList.Add(CatalogRows.NewMapButton(manager, editMap));
			mapList.MakeButtonsActOnPress();
		}

	}
}
