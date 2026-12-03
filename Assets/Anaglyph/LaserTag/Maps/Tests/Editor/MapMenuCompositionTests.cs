using System.Collections;
using System.Linq;
using System.Reflection;
using Anaglyph.LaserTag.Interface;
using Anaglyph.LaserTag.MapEditor;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Operator;
using Anaglyph.Menu;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.Localization.Pseudo;
using UnityEngine.Localization.Settings;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Space = Anaglyph.LaserTag.Maps.Space;

namespace Anaglyph.LaserTag.Tests
{
	public class MapMenuCompositionTests
	{
		private const string sharedPath = "Assets/Anaglyph/LaserTag/Interface/Shared/Game/";
		private MapMenuCompositionTestWindow window;
		private Locale previousLocale;
		[SetUp]
		public void SetUp()
		{
			previousLocale = LocalizationSettings.SelectedLocale;
			LocalizationSettings.SelectedLocale = AssetDatabase.LoadAssetAtPath<Locale>(
				"Assets/Anaglyph/LaserTag/Localization/English.asset");
			window = ScriptableObject.CreateInstance<MapMenuCompositionTestWindow>();
			window.position = new Rect(100, 100, 1200, 900);
			window.Show();
		}

		[TearDown]
		public void TearDown()
		{
			window.Close();
			LocalizationSettings.SelectedLocale = previousLocale;
		}

		private VisualElement Load(string path)
		{
			var asset = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(path);
			Assert.That(asset, Is.Not.Null, path);
			var root = asset.CloneTree();
			root.style.flexGrow = 1;
			window.rootVisualElement.Add(root);
			return root;
		}

		[UnityTest]
		public IEnumerator OperatorComposesSharedMapFieldsWithoutHeadsetTools()
		{
			var desktop = Load("Assets/Anaglyph/LaserTag/Operator/OperatorMenu.uxml");
			var headset = Load("Assets/Anaglyph/LaserTag/Interface/Main Menu/Game/GameMenu.uxml");
			var palette = Load("Assets/Anaglyph/LaserTag/MapEditor/MapEditorPalette.uxml");
			for (int i = 0; i < 2; i++) yield return null;

			Assert.That(headset.Q("loaded-space-maps-section").Q<Button>("probe-maps-button"), Is.Not.Null);
			foreach (var root in new[] { desktop, headset })
			{
				Assert.That(root.Q("map-name-section")?.Q<TextField>("map-name-field"), Is.Not.Null);
				var catalog = root.Q("map-catalog-section");
				Assert.That(catalog, Is.Not.Null);
				Assert.That(catalog.Q<ScrollView>("map-list"), Is.Not.Null);
				Assert.That(catalog.Q("load-map-button"), Is.Null);
				Assert.That(catalog.Q("probe-maps-button"), Is.Null);
				foreach (string action in new[] { "new-space-button" })
					Assert.That(catalog.Q<Button>(action), Is.Not.Null, action);
				foreach (string removed in new[] { "space-picker", "load-space-button", "duplicate-map-button", "current-space-label", "undo-space-rebase" })
					Assert.That(root.Q(removed), Is.Null, removed);
				Assert.That(root.Q("space-details"), Is.Null, "spaces are renamed in their catalog row");
				Assert.That(root.Q("delete-space-modal"), Is.Null);
				Assert.That(root.Q<AlertPage>(), Is.Not.Null);
			}

			var editing = desktop.Q<NavPage>("map-editing-page");
			Assert.That(editing, Is.Not.Null);
			Assert.That(editing.Q("map-name-section"), Is.Not.Null);
			foreach (var root in new[] { desktop, headset })
				Assert.That(root.Q("map-editing-nav"), Is.Null);
			var done = palette.Q<Button>("done-button");
			Assert.That(done, Is.Not.Null);
			Assert.That(done.GetFirstAncestorOfType<NavView>(), Is.Null,
				"Done remains visible outside the mode-specific navigation pages.");
		}

		[Test]
		public void HeadsetMapsPageWaitsForItsSpaceAndLeadsToManage()
		{
			Assert.That(SpaceManager.Instance, Is.Null);
			var root = Load("Assets/Anaglyph/LaserTag/Interface/Main Menu/Game/GameMenu.uxml");
			var maps = root.Q<NavView>("maps-nav");
			Assert.That(maps.FirstPageName, Is.EqualTo("maps-page"));
			var section = maps.GetPage("maps-page").Q("loaded-space-maps-section");
			using var binder = new LoadedSpaceMapsBinder(section, () => { });
			Assert.That(section.Q<FlashingLabel>("recognizing-space-label").style.display.value, Is.EqualTo(DisplayStyle.Flex));
			Assert.That(section.Q("map-list").style.display.value, Is.EqualTo(DisplayStyle.None));
			Assert.That(section.Q<Anaglyph.Menu.NavButton>("manage-maps-button"), Is.Not.Null);
			Assert.That(section.Q("space-row"), Is.Null);
			Assert.That(maps.GetPage("manage-maps-page").Q("map-catalog-section"), Is.Not.Null);
		}

		[UnityTest]
		public IEnumerator MapRowLoadsOnPressAndHidesItsActionsUntilHovered()
		{
			Assert.That(SpaceManager.Instance, Is.Null);
			var root = Load("Assets/Anaglyph/LaserTag/Interface/Main Menu/Game/GameMenu.uxml");
			root.Q<NavView>("match-nav").AddToClassList("game-menu-hidden");
			root.Q<NavView>("maps-nav").RemoveFromClassList("game-menu-hidden");
			var list = root.Q<NavView>("maps-nav").GetPage("maps-page").Q<ScrollView>("map-list");
			var row = new CatalogRows().Build(CatalogRows.ForMap(Map.Create("Arena"), false, null, () => { }));
			list.Add(row);
			for (int i = 0; i < 2; i++) yield return null;
			Assert.That(row.Q("load-map-button"), Is.Null);
			Assert.That(row.Q<Button>("map-row-button"), Is.Not.Null);
			Assert.That(row.ClassListContains(CatalogRows.UnloadableUssClassName), Is.True);
			foreach (string action in new[] { "edit-map-button", "delete-map-button" })
				Assert.That(row.Q(action).resolvedStyle.display, Is.EqualTo(DisplayStyle.None), action);
		}

		[UnityTest]
		public IEnumerator EditTurnsASpaceEntryIntoANameFieldUntilItLosesFocus()
		{
			var list = new VisualElement();
			window.rootVisualElement.Add(list);
			string name = "Hall";
			var renames = new System.Collections.Generic.List<string>();
			CatalogRows rows = null;
			void Rebuild()
			{
				rows.BeginRebuild();
				list.Clear();
				list.Add(rows.Build(new CatalogRows.Entry
				{
					Kind = CatalogRows.SpaceKind, Id = "a", Name = name, Current = true, MaxNameLength = 40,
					Load = () => { }, Delete = () => { },
					Edit = () => rows.BeginRename(CatalogRows.SpaceKind, "a"),
					Rename = typed => { renames.Add(typed); name = typed; return true; },
				}));
			}
			rows = new CatalogRows(Rebuild);
			Rebuild();
			Assert.That(list.Q<Button>("space-row-button"), Is.Not.Null);
			Assert.That(list.Q<TextField>("space-name-field"), Is.Null);

			rows.BeginRename(CatalogRows.SpaceKind, "a");
			var field = list.Q<TextField>("space-name-field");
			Assert.That(field, Is.Not.Null);
			Assert.That(field.value, Is.EqualTo("Hall"));
			Assert.That(list.Q("space-row-button"), Is.Null);
			Assert.That(list.Q("space-row").ClassListContains(CatalogRows.RenamingUssClassName), Is.True);

			field.value = "Great hall";
			Rebuild();
			field = list.Q<TextField>("space-name-field");
			Assert.That(field.value, Is.EqualTo("Great hall"), "rows built again mid-rename keep what was typed");
			Assert.That(renames, Is.Empty, "the field replaced by a rebuild does not finish the rename");
			for (int i = 0; i < 2; i++) yield return null;

			using (var blur = FocusOutEvent.GetPooled(field, null, FocusChangeDirection.unspecified, field.focusController))
				field.SendEvent(blur);
			Assert.That(renames, Is.EqualTo(new[] { "Great hall" }));
			Assert.That(list.Q<TextField>("space-name-field"), Is.Null);
			Assert.That(list.Q<Button>("space-row-button").Q<Label>().text, Is.EqualTo("Great hall"));

			rows.BeginRename(CatalogRows.SpaceKind, "a");
			field = list.Q<TextField>("space-name-field");
			field.value = "Discarded";
			using (var escape = KeyDownEvent.GetPooled('\0', KeyCode.Escape, EventModifiers.None))
			{
				escape.target = field;
				field.SendEvent(escape);
			}
			Assert.That(renames.Count, Is.EqualTo(1), "escape leaves the name as it was");
			Assert.That(list.Q<TextField>("space-name-field"), Is.Null);
		}

		[UnityTest]
		public IEnumerator HoveringAMapEntryMakesRoomForItsActionsUntilThePointerLeaves()
		{
			window.wantsMouseMove = true;
			var root = Load("Assets/Anaglyph/LaserTag/Interface/Main Menu/Game/GameMenu.uxml");
			root.Q<NavView>("match-nav").AddToClassList("game-menu-hidden");
			root.Q<NavView>("maps-nav").RemoveFromClassList("game-menu-hidden");
			var list = root.Q<NavView>("maps-nav").GetPage("maps-page").Q<ScrollView>("map-list");
			var row = new CatalogRows().Build(CatalogRows.ForMap(Map.Create("Arena"), false, null, () => { }));
			list.Add(row);
			var main = row.Q("map-row-button"); var delete = row.Q("delete-map-button");
			for (int i = 0; i < 3; i++) yield return null;
			float fullWidth = main.layout.width;
			float mainOuterWidth = fullWidth + main.resolvedStyle.marginLeft + main.resolvedStyle.marginRight;
			Assert.That(mainOuterWidth, Is.EqualTo(row.contentRect.width).Within(1), "the map button spans the entry");

			// where the actions appear, so the pointer ends up over a child that was hidden
			var nearRightEnd = new Vector2(main.worldBound.xMax - 20, main.worldBound.center.y);
			for (int frame = 0; frame < 6; frame++)
			{
				window.SendEvent(new Event { type = EventType.MouseMove, mousePosition = nearRightEnd });
				yield return null;
				if (frame == 0) continue;
				Assert.That(delete.resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex), $"frame {frame}");
				Assert.That(main.layout.width, Is.LessThan(fullWidth), $"frame {frame}");
			}
			Assert.That(root.panel.Pick(nearRightEnd), Is.SameAs(delete));

			window.SendEvent(new Event { type = EventType.MouseMove, mousePosition = new Vector2(row.worldBound.center.x, row.worldBound.yMax + 200) });
			for (int i = 0; i < 2; i++) yield return null;
			Assert.That(delete.resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
			Assert.That(main.layout.width, Is.EqualTo(fullWidth).Within(0.5f));
		}

		[UnityTest]
		public IEnumerator SwipingAnEntryLeftRevealsItsActionAndAFullSwipeRunsIt()
		{
			bool actedOnRelease = ActOnPress.ActsOnRelease;
			ActOnPress.ActsOnRelease = true;
			try
			{
				int loads = 0, runs = 0;
				var row = new VisualElement { style = { flexDirection = FlexDirection.Row, height = 48, width = 400 } };
				var main = new Button { clickable = new PressClickable(() => loads++), style = { flexGrow = 1 } };
				var action = new Button();
				row.Add(main); row.Add(action);
				var swipe = new SwipeToReveal(action, 80, () => runs++);
				row.AddManipulator(swipe);
				window.rootVisualElement.Add(row);
				var outside = new VisualElement { style = { height = 100 } };
				window.rootVisualElement.Add(outside);
				for (int i = 0; i < 2; i++) yield return null;

				Vector2 start = new(row.worldBound.xMax - 20, row.worldBound.center.y);
				void SendTouch(TouchPhase phase, Vector2 at)
				{
					var touch = new Touch { fingerId = 0, position = at, phase = phase };
					EventBase evt = phase switch
					{
						TouchPhase.Began => PointerDownEvent.GetPooled(touch),
						TouchPhase.Moved => PointerMoveEvent.GetPooled(touch),
						_ => PointerUpEvent.GetPooled(touch),
					};
					using (evt) row.panel.visualTree.SendEvent(evt);
				}
				IEnumerator Swipe(float distance)
				{
					SendTouch(TouchPhase.Began, start);
					for (int step = 1; step <= 4; step++) SendTouch(TouchPhase.Moved, start - new Vector2(distance * step / 4, 0));
					yield return null;
					SendTouch(TouchPhase.Ended, start - new Vector2(distance, 0));
					yield return Settle();
				}
				IEnumerator Settle()
				{
					double until = EditorApplication.timeSinceStartup + 0.4;
					while (EditorApplication.timeSinceStartup < until) { window.Repaint(); yield return null; }
				}

				yield return Swipe(60);
				Assert.That(swipe.IsOpen, Is.True, "a short swipe leaves the action open");
				Assert.That(action.resolvedStyle.width, Is.EqualTo(80).Within(1));
				Assert.That(loads, Is.Zero, "the swipe does not press the entry");

				SendTouch(TouchPhase.Began, outside.worldBound.center);
				SendTouch(TouchPhase.Ended, outside.worldBound.center);
				yield return Settle();
				Assert.That(swipe.IsOpen, Is.False, "a press elsewhere closes it");
				Assert.That(action.style.width.keyword, Is.EqualTo(StyleKeyword.Null), "the action returns to its own style");

				yield return Swipe(300);
				Assert.That(runs, Is.EqualTo(1), "a long swipe runs the action");
				Assert.That(loads, Is.Zero);

				SendTouch(TouchPhase.Began, main.worldBound.center);
				yield return null;
				SendTouch(TouchPhase.Ended, main.worldBound.center);
				yield return null;
				Assert.That(loads, Is.EqualTo(1), "a tap still presses the entry");
			}
			finally { ActOnPress.ActsOnRelease = actedOnRelease; }
		}

		[UnityTest]
		public IEnumerator OperatorCatalogKeepsMapsReachableInAShortSidebar()
		{
			window.position = new Rect(100, 100, 1280, 800);
			window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>("Assets/Anaglyph/LaserTag/Interface/LaserTagRuntimeTheme.tss"));
			var root = Load("Assets/Anaglyph/LaserTag/Operator/OperatorMenu.uxml");
			root.Q<TabView>("tabs").activeTab = root.Q<Tab>("maps-tab");
			using var picker = new MapPickerBinder(true);
			picker.Bind(root.Q("map-catalog-section"), () => { });
			for (int i = 0; i < 8; i++) root.Q<ScrollView>("map-list").Add(new Button { text = "Layout " + i });
			for (int i = 0; i < 4; i++) yield return null;
			Assert.That(root.Q("map-list").resolvedStyle.height, Is.GreaterThanOrEqualTo(180));
			Assert.That(root.Q("map-editing-page").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
			Assert.That(root.Q("new-space-button").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
			var mapList = root.Q<ScrollView>("map-list");
			Assert.That(root.Q<ScrollView>(className: "operator-map-catalog-scroll"), Is.Null);
			Assert.That(mapList.contentContainer.layout.height, Is.GreaterThan(mapList.contentViewport.layout.height));
			Assert.That(root.Q("new-space-button").worldBound.yMax, Is.LessThanOrEqualTo(root.Q<NavPage>("maps-page").worldBound.yMax + 1));
		}

		[TestCase(true)]
		[TestCase(false)]
		public void MapControlsOverrideUIBuilderDisplaySettingsWhenBound(bool operatorMode)
		{
			Assert.That(SpaceManager.Instance, Is.Null);
			var root = Load("Assets/Anaglyph/LaserTag/Operator/OperatorMenu.uxml");
			root.Q("new-space-button").style.display = operatorMode ? DisplayStyle.None : DisplayStyle.Flex;
			using var picker = new MapPickerBinder(operatorMode);
			picker.Bind(root.Q("map-catalog-section"), () => { });
			Assert.That(root.Q("new-space-button").style.display.value, Is.EqualTo(operatorMode ? DisplayStyle.Flex : DisplayStyle.None));
		}

		[UnityTest]
		public IEnumerator SharedMapFieldsBindAloneAndOperatorErrorsReturnToMapSettings()
		{
			Assert.That(SpaceManager.Instance, Is.Null, "This test must not change an active map.");
			var catalog = Load(sharedPath + "MapCatalog.uxml");
			var name = Load(sharedPath + "MapNameField.uxml");
			foreach (var fragment in new[] { catalog, name })
			{
				Assert.That(fragment.Q<NavView>(), Is.Null);
			}
			for (int i = 0; i < 2; i++) yield return null;
			for (int binding = 0; binding < 2; binding++)
			{
				using var nameBinder = new MapNameBinder(name.Q("map-name-section"));
				nameBinder.Refresh();
				Assert.That(name.Q<TextField>("map-name-field").enabledSelf, Is.False);
			}
			catalog.RemoveFromHierarchy();
			name.RemoveFromHierarchy();

			var desktop = Load("Assets/Anaglyph/LaserTag/Operator/OperatorMenu.uxml");
			desktop.MakeButtonsActOnPress();
			desktop.Q("update-popup-backdrop").style.display = DisplayStyle.None;
			desktop.Q<TabView>("tabs").activeTab = desktop.Q<Tab>("maps-tab");
			var navigation = desktop.Q<NavView>("maps-nav");
			var settings = navigation.GetPage("map-editing-page");
			Assert.That(settings.Q<Label>("map-editing-unsupported-label"), Is.Not.Null);
			navigation.GoToPage(settings);
			using var errors = new MenuAlerts(MenuErrorArea.Game);
			errors.Bind(navigation);
			errors.Show(MenuAlerts.Error("Space change unavailable", "Test detail"));
			Assert.That(navigation.CurrentPage.name, Is.EqualTo("alert"));
			for (int i = 0; i < 2; i++) yield return null;
			var dismiss = navigation.CurrentPage.Q<Button>("alert-primary-button");
			using (var down = PointerDownEvent.GetPooled(new Event
				{ type = EventType.MouseDown, button = 0, mousePosition = dismiss.worldBound.center }))
				dismiss.SendEvent(down);
			using (var up = PointerUpEvent.GetPooled(new Event
				{ type = EventType.MouseUp, button = 0, mousePosition = dismiss.worldBound.center }))
				dismiss.SendEvent(up);
			Assert.That(navigation.CurrentPage, Is.SameAs(settings));
			Assert.That(settings.Q<NavView>(), Is.Null);
			Assert.That(settings.Q("map-name-field"), Is.Not.Null);
		}

	}

	public sealed class MapMenuCompositionTestWindow : EditorWindow { }

	/// <summary>
	/// A SpaceManager on an inactive object, so Awake never runs: its store sits in a temp
	/// directory, and the shown space is set directly.
	/// </summary>
	internal sealed class SpaceManagerTestContext : System.IDisposable
	{
		private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
		private readonly SpaceManager manager;
		private readonly SpaceManager previous;
		private readonly string directory;
		public SpaceStore Store { get; }

		public SpaceManagerTestContext(SpaceManager manager, ColocationManager colocation, Space space)
		{
			this.manager = manager;
			previous = SpaceManager.Instance;
			directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lasertag-context-" + System.Guid.NewGuid().ToString("N"));
			Store = new SpaceStore(directory);
			var sync = new SpaceSync(manager);
			Set(manager, "store", Store);
			Set(manager, "colocationManager", colocation);
			typeof(SpaceManager).GetProperty("Sync").SetValue(manager, sync);
			typeof(SpaceManager).GetProperty("Instance").SetValue(null, manager);
			ShowSpace(space);
		}

		public void ShowSpace(Space space)
		{
			Set(manager, "space", space);
			if (space != null) ((System.Collections.Generic.List<Space>)Get(manager, "spaces")).Add(space);
		}

		public void ShowMap(Map map)
		{
			Set(manager, "map", map);
			typeof(SpaceManager).GetProperty("MapRevision").SetValue(manager, System.Guid.NewGuid());
		}

		private static void Set(object owner, string field, object value) => owner.GetType().GetField(field, Private).SetValue(owner, value);
		private static object Get(object owner, string field) => owner.GetType().GetField(field, Private).GetValue(owner);

		public void Dispose()
		{
			typeof(SpaceManager).GetProperty("Instance").SetValue(null, previous);
			if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true);
		}
	}
}
