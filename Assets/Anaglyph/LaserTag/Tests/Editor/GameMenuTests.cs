using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Anaglyph.LaserTag.Interface;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using NUnit.Framework;
using Unity.Netcode;
using UnityEditor;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Settings;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;
using TeamBase = Anaglyph.LaserTag.Objects.Gameplay.Base.Base;
using TeamFlag = Anaglyph.LaserTag.Objects.Gameplay.Flag.Flag;

namespace Anaglyph.LaserTag.Tests
{
	public class GameMenuTests
	{
		private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
		private GameObject owner;
		private GameMenu menu;
		private MapEditor.MapObjectDatabase objects;
		private MenuPresentationTestWindow window;
		private VisualElement root;
		private NavView maps, match;
		private Locale previousLocale;
		private MapEditor.Tools.MapEditorTool.Mode previousMode;
		private readonly List<TeamBase> bases = new();
		private readonly List<GameObject> flags = new();

		private void Call(string method, params object[] arguments) =>
			typeof(GameMenu).GetMethod(method, Private).Invoke(menu, arguments);
		private T Handler<T>(string method) where T : Delegate =>
			(T)Delegate.CreateDelegate(typeof(T), menu, typeof(GameMenu).GetMethod(method, Private));

		[SetUp]
		public void SetUp()
		{
			Assert.That(SpaceManager.Instance, Is.Null);
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
			Assert.That(TeamBase.AllBases, Is.Empty);
			previousMode = MapEditor.Tools.MapEditorTool.CurrentMode;
			previousLocale = LocalizationSettings.SelectedLocale;
			LocalizationSettings.SelectedLocale = AssetDatabase.LoadAssetAtPath<Locale>(
				"Assets/Anaglyph/LaserTag/Localization/English.asset");
			window = ScriptableObject.CreateInstance<MenuPresentationTestWindow>();
			window.Show();
			window.position = new Rect(100, 100, 760, 540);
			window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(
				"Assets/Anaglyph/LaserTag/Interface/LaserTagRuntimeTheme.tss"));
			VisualElement shell = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
				"Assets/Anaglyph/LaserTag/Interface/Main Menu/MainMenu.uxml").CloneTree();
			shell.style.width = 720;
			shell.style.height = 480;
			shell.style.flexShrink = 0;
			window.rootVisualElement.Add(shell);
			NavView session = shell.Q<NavView>("session-nav");
			session.GoToPage("match-session-page");
			root = shell.Q("match-view");
			maps = root.Q<NavView>("maps-nav");
			match = root.Q<NavView>("match-nav");
			owner = new GameObject("Game menu test");
			owner.SetActive(false);
			owner.AddComponent<MapManagerUI>();
			menu = owner.AddComponent<GameMenu>();
			objects = AssetDatabase.LoadAssetAtPath<MapEditor.MapObjectDatabase>("Assets/Anaglyph/LaserTag/Objects/Map Object Databse.asset");
			var serializedMenu = new SerializedObject(menu);
			serializedMenu.FindProperty("objectDatabase").objectReferenceValue = objects;
			serializedMenu.ApplyModifiedPropertiesWithoutUndo();
			Bind();
		}

		private bool MapReady => root.Q<Button>("start-match-button").enabledSelf;
		private Button Entry(string prefabId) => match.Q<Button>("match-object-" + prefabId);
		private MapEditor.MapObject Prefab(Func<MapEditor.MapObject, bool> matches)
		{
			foreach (var category in objects.Categories)
				foreach (var entry in category.Objects)
					if (entry.Prefab != null && entry.OfferedInPalette(false) && matches(entry.Prefab)) return entry.Prefab;
			return null;
		}

		private void Bind()
		{
			Call("InitializeUI", root);
			MapEditor.MapEditor.ActiveChanged += Handler<Action<bool>>("OnMapEditorStateChanged");
			Call("OnMatchStateChanged", MatchState.NotPlaying);
			Call("ShowSection", GameMenu.Section.Match);
		}

		[TearDown]
		public void TearDown()
		{
			Call("OnDisable");
			MapEditor.Tools.MapEditorTool.SetMode(previousMode);
			Object.DestroyImmediate(owner);
			window.Close();
			foreach (var homeBase in bases)
			{
				TeamBase.AllBases.Remove(homeBase);
				if (homeBase) Object.DestroyImmediate(homeBase.gameObject);
			}
			bases.Clear();
			foreach (var flag in flags) Object.DestroyImmediate(flag);
			flags.Clear();
			LocalizationSettings.SelectedLocale = previousLocale;
		}

		[UnityTest]
		public IEnumerator MatchAndPlayingHaveSessionControls()
		{
			yield return Layout();
			NavPage page = root.GetFirstAncestorOfType<NavPage>();
			VisualElement header = match.CurrentPage.Q("match-header");
			Assert.That(header.Q<Button>("match-back-button"), Is.Null);
			Assert.That(header.Q<Label>(className: "menu-word").pickingMode, Is.EqualTo(PickingMode.Ignore));
			Assert.That(window.rootVisualElement.Q("menu-status"), Is.Null);
			foreach (string name in new[] { "match-page", "playing-page" })
			{
				NavPage destination = match.GetPage(name);
				Assert.That(destination.Q<Label>("connect-address").pickingMode, Is.EqualTo(PickingMode.Ignore));
				Assert.That(destination.Q<Button>("open-settings-button"), Is.Not.Null);
				Assert.That(destination.Q<Button>("leave-session-button"), Is.Not.Null);
			}
			Assert.That(page.ParentView.CanGoBack, Is.False);
			Assert.That(match.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
			Assert.That(maps.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
			Assert.That(match.CurrentPage.Q<NavHeader>(), Is.Null);
			Assert.That(match.CurrentPage.Q("match-grid").worldBound.height, Is.GreaterThan(0));
			Assert.That(page.layout.size, Is.EqualTo(new Vector2(720, 480)));
			Assert.That(page.resolvedStyle.backgroundColor.a, Is.Zero);
			Assert.That(window.rootVisualElement.Q("menu-tabs"), Is.Null);
			Assert.That(page.resolvedStyle.borderTopWidth, Is.Zero);
			Assert.That(root.Q("game-menu-panel").resolvedStyle.borderTopWidth, Is.Zero);
			Assert.That(root.Q("game-menu-panel").layout.height, Is.EqualTo(page.contentRect.height).Within(0.1f));
		}

		[TestCase(MatchState.Mustering)]
		[TestCase(MatchState.Countdown)]
		[TestCase(MatchState.Playing)]
		[TestCase(MatchState.RoundBreak)]
		public void ActiveMatchClosesTheEditor(MatchState state)
		{
			Call("ShowMatchObjects");
			Assert.That(MapEditor.MapEditor.IsActive, Is.True);
			Call("OnMatchStateChanged", state);
			Assert.That(match.CurrentPage.name, Is.EqualTo("playing-page"));
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
			Call("OnMatchStateChanged", MatchState.NotPlaying);
			Assert.That(match.CurrentPage.name, Is.EqualTo("match-page"));
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
		}

		[UnityTest]
		public IEnumerator ErrorsPreserveThePlacementPage()
		{
			Call("ShowMatchObjects");
			var shell = root.Q<NavView>("game-nav");
			using var errors = new MenuAlerts(MenuErrorArea.Game);
			errors.Bind(shell);
			errors.Show(MenuAlerts.Error("Test error", "Test details"));
			Assert.That(shell.CurrentPage.name, Is.EqualTo("alert"));
			yield return Layout();
			Press(root.Q<Button>("alert-primary-button"));
			Assert.That(shell.CurrentPage.name, Is.EqualTo("home-page"));
			Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
			Assert.That(maps.ClassListContains("game-menu-hidden"), Is.True);
		}

		[Test]
		public void RebindingKeepsThePlacementPageAndResumesTheEditor()
		{
			Call("ShowMatchObjects");
			for (int cycle = 0; cycle < 3; cycle++)
			{
				Call("OnDisable");
				Assert.That(MapEditor.MapEditor.IsActive, Is.False);
				Bind();
				Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
				Assert.That(MapEditor.MapEditor.IsActive, Is.True);
			}
		}

		[Test]
		public void XrTouchAreaCoversBackChevronAndMatchActionsInsideLargerDocument()
		{
			GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Anaglyph/LaserTag/Interface/Main Menu/Menu.prefab");
			UIToolkitPanelXRSetup panel = prefab.GetComponent<MainMenuController>().GamePanel;
			Assert.That(panel.GetComponent<ConnectionMenu>(), Is.Not.Null);
			Assert.That(panel.GetComponent<SettingsMenu>(), Is.Not.Null);
			Assert.That(panel.GetComponent<GameMenu>(), Is.Not.Null);
			Assert.That(panel.GetComponent<UIDocument>().worldSpaceSize, Is.EqualTo(new Vector2(1440, 800)));
			Assert.That(panel.ContentSizeInLocalUnits, Is.EqualTo(new Vector2(7.2f, 4.8f)));
			BoxCollider collider = panel.GetComponent<BoxCollider>();
			Assert.That(collider.size.x, Is.EqualTo(7.84f).Within(.001f));
			Assert.That(collider.size.y, Is.EqualTo(5.76f).Within(.001f));
			Assert.That(collider.center.x, Is.Zero);
			Assert.That(collider.center.y, Is.EqualTo(-.48f).Within(.001f));
		}

		[UnityTest]
		public IEnumerator StartOpensSetupUntilTheMapIsReady()
		{
			Button setup = root.Q<Button>("setup-map-button");
			Button start = root.Q<Button>("start-button");
			Button startOnHand = root.Q<Button>("start-match-button");
			Call("RefreshMatchObjects");
			yield return Layout();
			Assert.That(setup.text, Is.EqualTo("Map"));
			Assert.That(start.text, Is.EqualTo("Start"));
			Assert.That(start.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
			Assert.That(setup.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
			Assert.That(MapReady, Is.False);

			Press(start);
			Assert.That(root.GetFirstAncestorOfType<NavPage>().ParentView.CanGoBack, Is.False);
			Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
			Assert.That(MapEditor.MapEditor.IsActive, Is.True);
			Assert.That(match.Query<Button>(className: MatchObjectsBinder.EntryUssClassName).ToList().Count, Is.EqualTo(6));
			var redBase = Prefab(p => p.GetComponent<TeamBase>() != null);
			Assert.That(Entry(redBase.PrefabId).ClassListContains(MatchObjectsBinder.NeededUssClassName), Is.True);
			Assert.That(startOnHand.enabledSelf, Is.False);

			AddBase(Teams.Red);
			Call("RefreshMatchObjects");
			Assert.That(startOnHand.enabledSelf, Is.False);
			AddBase(Teams.Blue);
			Call("RefreshMatchObjects");
			Assert.That(startOnHand.enabledSelf, Is.True);
			Assert.That(Entry(redBase.PrefabId).ClassListContains(MatchObjectsBinder.NeededUssClassName), Is.False);

			match.GoBack();
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
			Assert.That(MapReady, Is.True);
			Press(setup);
			Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
		}

		[Test]
		public void SetupStartsWithTheRedBaseArmedAndPressingAnEntryArmsItsObject()
		{
			Call("ShowMatchObjects");
			var armedFirst = MapEditor.Tools.MapEditorTool.SelectedObject;
			Assert.That(MapEditor.Tools.MapEditorTool.CurrentMode, Is.EqualTo(MapEditor.Tools.MapEditorTool.Mode.Place));
			Assert.That(armedFirst.GetComponent<TeamBase>(), Is.Not.Null);
			Assert.That(armedFirst.GetComponentInChildren<TeamOwner>(true).Team, Is.EqualTo(Teams.Red));
			Call("RefreshMatchObjects");
			Assert.That(Entry(armedFirst.PrefabId).ClassListContains(MatchObjectsBinder.ArmedUssClassName), Is.True);

			var flag = Prefab(p => p.GetComponent<TeamFlag>() != null);
			Call("ArmObjectForPlacing", flag);
			Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
			Assert.That(MapEditor.MapEditor.IsActive, Is.True);
			Assert.That(MapEditor.Tools.MapEditorTool.CurrentMode, Is.EqualTo(MapEditor.Tools.MapEditorTool.Mode.Place));
			Assert.That(MapEditor.Tools.MapEditorTool.SelectedObject, Is.SameAs(flag));
			Assert.That(Entry(flag.PrefabId).ClassListContains(MatchObjectsBinder.ArmedUssClassName), Is.True);
			Assert.That(Entry(armedFirst.PrefabId).ClassListContains(MatchObjectsBinder.ArmedUssClassName), Is.False);
			Call("ArmObjectForPlacing", flag);
			Assert.That(MapEditor.Tools.MapEditorTool.SelectedObject, Is.SameAs(flag), "An armed entry stays armed when pressed again.");
		}

		[Test]
		public void FlagCapturePointsNeedBothTeamFlagsInEveryRespawnMode()
		{
			AddBase(Teams.Red);
			AddBase(Teams.Blue);
			var points = root.Q<DetentField>("points-field");
			var respawn = root.Q<DetentField>("respawn-field");
			var flag = Prefab(p => p.GetComponent<TeamFlag>() != null);

			points.value = 0;
			Call("RefreshMatchObjects");
			Assert.That(MapReady, Is.True, "Kills need no flag.");

			points.value = 1;
			AddFlag(Teams.Red);
			for (int respawnChoice = 0; respawnChoice < 2; respawnChoice++)
			{
				respawn.value = respawnChoice;
				Call("RefreshMatchObjects");
				Assert.That(MapReady, Is.False, "One team's flag is not enough.");
				Assert.That(Entry(flag.PrefabId).ClassListContains(MatchObjectsBinder.NeededUssClassName), Is.True);
			}

			AddFlag(Teams.Blue);
			for (int respawnChoice = 0; respawnChoice < 2; respawnChoice++)
			{
				respawn.value = respawnChoice;
				Call("RefreshMatchObjects");
				Assert.That(MapReady, Is.True);
			}

			points.value = 0;
			Call("RefreshMatchObjects");
			Assert.That(MapReady, Is.True);
		}

		[Test]
		public void TimedOutRoundWithoutALeaderGoesToTheTeamDefendingTheOnlyFlags()
		{
			MatchSettings flagCaptures = MatchSettings.DemoGame();
			flagCaptures.pointsPerKill = 0;
			flagCaptures.pointsPerFlagCapture = 1;
			MatchSettings kills = MatchSettings.DemoGame();

			Assert.That(TimeoutWinner(flagCaptures), Is.EqualTo(0), "No flags: draw.");

			AddFlag(Teams.Blue);
			Assert.That(MapRequirements.TeamDefendingTheOnlyFlags, Is.EqualTo(Teams.Blue));
			Assert.That(TimeoutWinner(flagCaptures), Is.EqualTo(Teams.Blue));
			Assert.That(TimeoutWinner(kills), Is.EqualTo(0), "Flags decide nothing when kills earn the points.");

			AddFlag(Teams.Red);
			Assert.That(MapRequirements.TeamDefendingTheOnlyFlags, Is.EqualTo(0));
			Assert.That(TimeoutWinner(flagCaptures), Is.EqualTo(0), "Both teams attack: draw.");
		}

		[Test]
		public void RequirementsFollowTeamChangesAndExcludeInactiveBases()
		{
			var red = AddBase(Teams.Red);
			var other = AddBase(Teams.Red);
			AddBase(0);
			Assert.That(MapRequirements.HasBothTeamBases, Is.False);
			SetTeam(other, Teams.Blue);
			Assert.That(MapRequirements.HasBothTeamBases, Is.True);
			red.enabled = false;
			Assert.That(MapRequirements.HasBothTeamBases, Is.False);
			red.enabled = true;
			other.gameObject.SetActive(false);
			Assert.That(MapRequirements.HasBothTeamBases, Is.False);
			other.gameObject.SetActive(true);
			Assert.That(MapRequirements.HasBothTeamBases, Is.True);
		}

		[Test]
		public void ClosingTheEditorKeepsTheSetupPageAndAnEntryReopensIt()
		{
			Call("ShowMatchObjects");
			Assert.That(MapEditor.MapEditor.IsActive, Is.True);
			MapEditor.MapEditor.SetActive(false);
			Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
			Call("ArmObjectForPlacing", Prefab(p => p.GetComponent<TeamBase>() != null));
			Assert.That(MapEditor.MapEditor.IsActive, Is.True);
			match.GoBack();
			Assert.That(match.CurrentPage.name, Is.EqualTo("match-page"));
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
		}

		[Test]
		public void PlacementEndsWhenTheSessionDoes()
		{
			Call("ShowMatchObjects");
			Assert.That(MapEditor.MapEditor.IsActive, Is.True);
			Call("OnNetcodeStateChanged", NetcodeState.Disconnected);
			Assert.That(match.CurrentPage.name, Is.EqualTo("match-page"));
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
		}

		[Test]
		public void PlacementIsLeftWhenAMatchStartsElsewhere()
		{
			Call("ShowMatchObjects");
			Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
			Call("OnMatchStateChanged", MatchState.Playing);
			Assert.That(match.CurrentPage.name, Is.EqualTo("playing-page"));
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
			Call("OnMatchStateChanged", MatchState.NotPlaying);
			Assert.That(match.CurrentPage.name, Is.EqualTo("match-page"));
			Assert.That(MapEditor.MapEditor.IsActive, Is.False);
		}

		[Test]
		public void EditorOpenedElsewhereShowsObjectPlacement()
		{
			MapEditor.MapEditor.SetActive(true);
			Assert.That(match.CurrentPage.name, Is.EqualTo(MatchObjectsBinder.PageName));
			Assert.That(maps.ClassListContains("game-menu-hidden"), Is.True);
			Assert.That(MapEditor.MapEditor.IsActive, Is.True);
		}

		[UnityTest]
		public IEnumerator DemoControlsLiveInSettingsAndListTheSessionWeapons()
		{
			Assert.That(SessionWeaponSwitcher.Instance, Is.Null);
			Assert.That(SyncBus.Active, Is.False);
			var settings = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
				"Assets/Anaglyph/LaserTag/Interface/Main Menu/Settings/SettingsMenu.uxml").CloneTree();
			window.rootVisualElement.Add(settings);
			var navigation = settings.Q<NavView>();
			Assert.That(settings.Q<Toggle>("demo-mode-toggle"), Is.Null);
			Assert.That(settings.Q<NavButton>("demo-button").TargetPageName, Is.EqualTo("demo-page"));
			Assert.That(root.Q("demo-weapons"), Is.Null, "The game menu has no demo page.");

			var database = AssetDatabase.LoadAssetAtPath<WeaponDatabase>("Assets/Anaglyph/LaserTag/Weapons/Weapon Database.asset");
			var switcherOwner = new GameObject("Demo controls test");
			switcherOwner.SetActive(false);
			var switcher = switcherOwner.AddComponent<SessionWeaponSwitcher>();
			var serialized = new SerializedObject(switcher);
			serialized.FindProperty("database").objectReferenceValue = database;
			serialized.ApplyModifiedPropertiesWithoutUndo();
			typeof(SessionWeaponSwitcher).GetMethod("Awake", Private).Invoke(switcher, null);
			try
			{
				NavPage page = navigation.GetPage("demo-page");
				using var demo = new DemoControlsBinder(page);
				navigation.GoToPage("debugging-page");
				navigation.GoToPage(page);
				yield return Layout();
				var weapons = page.Q("demo-weapons");
				Assert.That(weapons.childCount, Is.EqualTo(database.Count));
				Assert.That(weapons.enabledSelf, Is.False, "Demo controls need a session.");
				for (int id = 0; id < database.Count; id++)
					Assert.That(weapons.Q<Button>($"demo-weapon-{id}").text, Is.EqualTo(database.GetWeapon(id).name));
				Assert.That(page.Q<Button>("show-debug-mesh-for-everyone").text, Is.EqualTo("Show mesh for everyone"));
				Assert.That(page.Q<Button>("hide-debug-mesh-for-everyone").enabledSelf, Is.False);
				Assert.That(page.Q<NavHeader>().Title, Is.EqualTo("Demo"));
			}
			finally
			{
				typeof(SessionWeaponSwitcher).GetMethod("OnDestroy", Private).Invoke(switcher, null);
				Object.DestroyImmediate(switcherOwner);
			}
		}

		private TeamBase AddBase(byte team)
		{
			var baseObject = new GameObject("Team base test");
			baseObject.SetActive(false);
			baseObject.AddComponent<NetworkObject>();
			var teamOwner = baseObject.AddComponent<TeamOwner>();
			var homeBase = baseObject.AddComponent<TeamBase>();
			bases.Add(homeBase);
			typeof(TeamBase).GetField("teamOwner", Private).SetValue(homeBase, teamOwner);
			SetTeam(homeBase, team);
			baseObject.SetActive(true);
			if (!TeamBase.AllBases.Contains(homeBase)) TeamBase.AllBases.Add(homeBase);
			return homeBase;
		}

		private void AddFlag(byte team)
		{
			GameObject flagObject = new("Flag test");
			flagObject.SetActive(false);
			flagObject.AddComponent<NetworkObject>();
			flagObject.AddComponent<CapsuleCollider>().isTrigger = true;
			TeamOwner teamOwner = flagObject.AddComponent<TeamOwner>();
			TeamFlag flag = flagObject.AddComponent<TeamFlag>();
			typeof(TeamFlag).GetField("teamOwner", Private).SetValue(flag, teamOwner);
			typeof(NetworkVariable<byte>).GetField("m_InternalValue", Private).SetValue(teamOwner.teamSync, team);
			flagObject.SetActive(true);
			flags.Add(flagObject);
		}

		private static byte TimeoutWinner(MatchSettings settings)
		{
			const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
			object settingsSync = typeof(MatchReferee).GetField("settingsSync", privateStatic).GetValue(null);
			FieldInfo current = settingsSync.GetType().GetField("current", Private);
			object previous = current.GetValue(settingsSync);
			current.SetValue(settingsSync, settings);
			try
			{
				return (byte)typeof(MatchReferee).GetMethod("GetTimeoutWinner", privateStatic).Invoke(null, null);
			}
			finally
			{
				current.SetValue(settingsSync, previous);
			}
		}

		private bool Shown(string elementName) =>
			match.Q(elementName).style.display.value == DisplayStyle.Flex;

		private static void SetTeam(TeamBase homeBase, byte team) =>
			typeof(NetworkVariable<byte>).GetField("m_InternalValue", Private)
				.SetValue(homeBase.TeamOwner.teamSync, team);

		private static IEnumerator Layout()
		{
			for (int frame = 0; frame < 5; frame++) yield return null;
		}

		private static void Press(Button button)
		{
			using (var down = PointerDownEvent.GetPooled(new Event
				{ type = EventType.MouseDown, button = 0, mousePosition = button.worldBound.center }))
			{
				down.target = button;
				button.SendEvent(down);
			}
			using (var up = PointerUpEvent.GetPooled(new Event
				{ type = EventType.MouseUp, button = 0, mousePosition = button.worldBound.center }))
			{
				up.target = button;
				button.SendEvent(up);
			}
		}
	}
}
