using System;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.MapEditor;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.LaserTag.Maps;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	[DefaultExecutionOrder(100)]
	public class GameMenu : MonoBehaviour
	{
		/// <summary>The menu shows one of two navigations: the match pages, or the space and map pages.</summary>
		public enum Section { Match, Maps }

		[SerializeField] private MapObjectDatabase objectDatabase;

		private MenuAlerts alerts;
		private MainMenuController menu;
		private NavView navView;
		private NavPage sessionPage;
		private NavHeader sessionHeader;
		private NavView mapsNavigation;
		private NavView matchNavigation;
		private Section shownSection = Section.Match;
		private bool matchInProgress;
		private bool updatingEditor;
		private NavPage playingPage;
		private NavPage editingMapPage;

		private readonly UIEventBindings bindings = new();
		private MapManagerUI mapManager;
		private MapProbeBinder mapProbe;
		private LoadedSpaceMapsBinder loadedSpaceMaps;
		private NavPage manageMapsPage;
		private MatchSettingsBinder matchSettings;
		private MatchObjectsBinder matchObjects;
		private NavPage matchObjectsPage;
		private bool placingMatchObjects;
		private float nextMatchObjectsRefresh;
		private const float MatchObjectsRefreshSeconds = .25f;
		private MapNameBinder mapName;

		public bool AtMatchRoot => shownSection == Section.Match && navView.CurrentPage?.name == "home-page" &&
			(matchNavigation.CurrentPage == playingPage || matchNavigation.CurrentPage?.name == matchNavigation.FirstPageName);

		private MatchReferee Referee => MatchReferee.Instance;

		private void Awake()
		{
			alerts = new MenuAlerts(MenuErrorArea.Game);
			menu = GetComponentInParent<MainMenuController>();
		}

		private void OnDestroy() => alerts?.Dispose();

		private void InitializeUI(VisualElement root)
		{
			if (root == null)
				throw new InvalidOperationException(
					"GameMenu requires an enabled UIDocument with a visual tree.");

			// must happen before anything subscribes to Button.clicked
			root.MakeButtonsActOnPress();

			sessionPage = root.GetFirstAncestorOfType<NavPage>();
			sessionHeader = Require<NavHeader>(sessionPage, "match-header");
			navView = Require<NavView>(root, "game-nav");
			mapsNavigation = Require<NavView>(root, "maps-nav");
			matchNavigation = Require<NavView>(root, "match-nav");
			playingPage = matchNavigation.GetPage("playing-page");
			editingMapPage = mapsNavigation.GetPage("editing-map-page");
			manageMapsPage = mapsNavigation.GetPage("manage-maps-page");
			matchObjectsPage = matchNavigation.GetPage(MatchObjectsBinder.PageName);

			mapManager = GetComponent<MapManagerUI>();
			if (mapManager == null)
				throw new InvalidOperationException("GameMenu requires MapManagerUI on the same object.");
			mapManager.Bind(Require<VisualElement>(root, "map-catalog-section"), ShowMapEditing, alerts);
			mapProbe = new MapProbeBinder(Require<Button>(root, "probe-maps-button"));
			loadedSpaceMaps = new LoadedSpaceMapsBinder(Require<VisualElement>(root, "loaded-space-maps-section"), ShowMapEditing);
			matchSettings = new MatchSettingsBinder(root);
			matchObjects = new MatchObjectsBinder(matchObjectsPage, objectDatabase, ArmObjectForPlacing, ArmWalls);
			mapName = new MapNameBinder(Require<VisualElement>(editingMapPage, "map-name-section"));
			mapsNavigation.Changed += OnNavPageChanged;
			matchNavigation.Changed += OnMatchPageChanged;
			navView.Changed += HandleGamePageChanged;
			sessionPage.NavigatingAway += LeaveMatchObjects;

			bindings.Click(matchSettings.SetupMapButton, ShowMatchObjects);
			bindings.Click(matchSettings.StartButton, QueueMatchIfReady);
			bindings.Click(matchObjects.StartButton, QueueMatchIfReady);
			bindings.Click(Require<Button>(root, "stop-button"), () => Referee?.EndMatch());
			bindings.Click(Require<Button>(root, "finish-editing-button"),
				() => MapEditor.MapEditor.SetActive(false));
		}

		private void OnEnable()
		{
			InitializeUI(Require<VisualElement>(GetComponent<UIDocument>().rootVisualElement, "match-view"));

			MatchReferee.StateChanged += OnMatchStateChanged;
			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			MapEditor.MapEditor.ActiveChanged += OnMapEditorStateChanged;
			if (menu != null)
			{
				menu.MenuRequestedWhileGamePanelOnHand += LeaveMatchObjects;
				menu.GamePanelJumpEnded += UpdateEditor;
				menu.VisibilityChanged += OnMenuVisibilityChanged;
				menu.TabChanged += OnTabChanged;
			}

			OnNetcodeStateChanged(NetcodeManagement.State);
			if (MapEditor.MapEditor.IsActive) OnMapEditorStateChanged(true);
			OnMatchStateChanged(MatchReferee.State);
			ShowSection(shownSection);
			alerts.Bind(navView);
		}

		private void OnDisable()
		{
			alerts?.Unbind();
			bindings.Dispose();
			mapManager?.Unbind();
			mapProbe?.Dispose();
			mapProbe = null;
			loadedSpaceMaps?.Dispose();
			loadedSpaceMaps = null;
			matchSettings?.Dispose();
			matchSettings = null;
			matchObjects?.Dispose();
			matchObjects = null;
			MatchReferee.StateChanged -= OnMatchStateChanged;
			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			MapEditor.MapEditor.ActiveChanged -= OnMapEditorStateChanged;
			if (menu != null)
			{
				menu.MenuRequestedWhileGamePanelOnHand -= LeaveMatchObjects;
				menu.GamePanelJumpEnded -= UpdateEditor;
				menu.VisibilityChanged -= OnMenuVisibilityChanged;
				menu.TabChanged -= OnTabChanged;
			}
			if (sessionPage != null) sessionPage.NavigatingAway -= LeaveMatchObjects;
			if (navView != null) navView.Changed -= HandleGamePageChanged;
			if (mapsNavigation != null) mapsNavigation.Changed -= OnNavPageChanged;
			if (matchNavigation != null) matchNavigation.Changed -= OnMatchPageChanged;
			SetEditorActive(false);
			MapEditor.MapEditor.SetHandPaletteHidden(false);
			menu?.SetGamePanelOnHand(false);
			mapName?.Dispose();
			mapName = null;
			navView = null;
			mapsNavigation = null;
			matchNavigation = null;
		}

		private void Update()
		{
			if (matchObjects != null && shownSection == Section.Match && Time.unscaledTime >= nextMatchObjectsRefresh)
				RefreshMatchObjects();
			if (shownSection != Section.Maps) return;
			if (mapsNavigation?.CurrentPage == editingMapPage) mapName?.Refresh();
		}

		private void HandleGamePageChanged(NavPage page) => RefreshSessionHeader();

		private void RefreshSessionHeader()
		{
			bool atRoot = AtMatchRoot;
			sessionPage.ShowBackButton = atRoot;
			sessionHeader.style.display = atRoot ? DisplayStyle.Flex : DisplayStyle.None;
		}

		private void ShowSection(Section section)
		{
			if (section == Section.Maps && matchInProgress) return;
			shownSection = section;
			RefreshSessionHeader();
			mapsNavigation.EnableInClassList("game-menu-hidden", section != Section.Maps);
			matchNavigation.EnableInClassList("game-menu-hidden", section != Section.Match);
			OnNavPageChanged(mapsNavigation.CurrentPage);
		}

		private void ArmObjectForPlacing(MapObject prefab)
		{
			ShowMatchObjects();
			MapEditorTool.SetMode(MapEditorTool.Mode.Place, prefab);
			RefreshMatchObjects();
		}

		private void ArmWalls()
		{
			ShowMatchObjects();
			MapEditorTool.SetMode(MapEditorTool.Mode.Wall);
			RefreshMatchObjects();
		}

		private void OnTabChanged()
		{
			if (menu.SettingsSelected && placingMatchObjects) LeaveMatchObjects();
		}

		// Closing the menu around the hand palette ends setup. With no off hand the palette is the panel in the
		// menu: the player closes it to place and opens it to choose, so setup goes on.
		private void OnMenuVisibilityChanged()
		{
			if (!menu.IsVisible && menu.GamePanelOnHand) LeaveMatchObjects();
			else UpdateEditor();
		}

		/// <summary>Opens the map setup page, with the editor on.</summary>
		public void ShowMapSetup() => ShowMatchObjects();

		private void ShowMatchObjects()
		{
			menu?.SelectSettings(false);
			placingMatchObjects = true;
			matchNavigation.GoToPage(matchObjectsPage);
			ShowSection(Section.Match);
			RefreshMatchObjects();
		}

		private void LeaveMatchObjects()
		{
			foreach (NavPage page in matchNavigation.History)
				if (page == matchObjectsPage)
				{
					matchNavigation.GoToPage(matchNavigation.FirstPageName);
					return;
				}
		}

		private bool RefreshMatchObjects()
		{
			nextMatchObjectsRefresh = Time.unscaledTime + MatchObjectsRefreshSeconds;
			bool ready = matchObjects.Refresh(matchSettings.Settings);
			matchSettings.StartButton.style.display = ready ? DisplayStyle.Flex : DisplayStyle.None;
			return ready;
		}

		private void QueueMatchIfReady()
		{
			if (!RefreshMatchObjects()) return;
			CloseMenuAtOnceIfThePanelIsOnTheHand();
			LeaveMatchObjects();
			if (Referee == null) return;
			Referee.QueueMatch(matchSettings.Settings);
			menu?.SetVisible(false);
		}

		// a match starting from the palette puts everything away with no flight back to the menu
		private void CloseMenuAtOnceIfThePanelIsOnTheHand()
		{
			if (menu != null && menu.GamePanelOnHand) menu.CloseImmediately();
		}

		private void OnMatchPageChanged(NavPage page)
		{
			RefreshSessionHeader();
			placingMatchObjects = page == matchObjectsPage;
			UpdateEditor();
			RefreshMatchObjects();
		}

		private void ShowMapEditing()
		{
			if (matchInProgress) return;
			mapsNavigation.PresentModal(editingMapPage, 10);
			ShowSection(Section.Maps);
			MapEditorTool.SetMode(MapEditorTool.Mode.Move);
		}

		private void UpdateEditor()
		{
			bool editingFromMaps = shownSection == Section.Maps && !matchInProgress &&
				mapsNavigation.CurrentPage == editingMapPage;
			bool placingForMatch = shownSection == Section.Match && placingMatchObjects &&
				matchNavigation.CurrentPage == matchObjectsPage;
			bool gamePanelIsThePalette = placingForMatch && menu != null && menu.IsVisible;
			// the game panel stays the palette while the menu is closed
			MapEditor.MapEditor.SetHandPaletteHidden(placingForMatch && menu != null);
			// in the room it goes to the off hand when both hands track, since the other one places, and stays there through lost tracking
			menu?.SetGamePanelOnHand(gamePanelIsThePalette &&
				(menu.OnScreen || menu.GamePanelOnHand || MainMenuController.BothHandsAreTracked));
			// the tools wait for the panel to land on the hand
			bool toolsReadyForMatch = placingForMatch && (menu == null || !menu.GamePanelIsJumpingToHand);
			SetEditorActive(editingFromMaps || toolsReadyForMatch);
			// setup always has an object or walls armed
			if (toolsReadyForMatch && MapEditorTool.CurrentMode == MapEditorTool.Mode.Move && matchObjects.DefaultObject != null)
				MapEditorTool.SetMode(MapEditorTool.Mode.Place, matchObjects.DefaultObject);
		}

		private void SetEditorActive(bool active)
		{
			updatingEditor = true;
			try { MapEditor.MapEditor.SetActive(active); }
			finally { updatingEditor = false; }
		}

		// no menu page leads to the maps section: leaving map editing returns to the match pages
		private bool IsBehindMapEditing(NavPage page) =>
			page == null || page == manageMapsPage || page.name == mapsNavigation.FirstPageName;

		private void OnNavPageChanged(NavPage page)
		{
			if (shownSection == Section.Maps && IsBehindMapEditing(page))
			{
				ShowSection(Section.Match);
				return;
			}
			if (page == editingMapPage) mapName.Refresh();
			UpdateEditor();
			if (shownSection == Section.Maps && page == manageMapsPage) mapProbe?.Probe();
		}

		private void OnMapEditorStateChanged(bool active)
		{
			if (updatingEditor) return;
			if (active)
			{
				if (matchInProgress) SetEditorActive(false);
				else ShowMatchObjects();
			}
			else
			{
				placingMatchObjects = false;
				RefreshMatchObjects();
				mapsNavigation.DismissModal(editingMapPage);
				UpdateEditor();
			}
		}

		private void OnMatchStateChanged(MatchState state)
		{
			bool playing = state != MatchState.NotPlaying;
			if (playing) CloseMenuAtOnceIfThePanelIsOnTheHand();
			if (playing) MapEditor.MapEditor.SetActive(false);
			if (playing) LeaveMatchObjects();
			matchInProgress = playing;
			matchNavigation.SetModalPresented(playingPage, playing, 20);
			if (playing) ShowSection(Section.Match);
		}

		private void OnNetcodeStateChanged(NetcodeState state)
		{
			// the panel is shown only in a session: placement ends with it
			if (state != NetcodeState.Connected) LeaveMatchObjects();
		}
	}
}
