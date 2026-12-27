using System.Collections.Generic;
using Anaglyph.LaserTag.Interface;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using UnityEditor;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>Supplies player layout and sample session data to UI Builder's preview tree.</summary>
	internal static class PlayerMenuPreview
	{
		private static TemplateContainer canvas;
		private static VisualElement page;
		private static MatchSettingsBinder match;
		private static readonly UIEventBindings navigation = new();
		private static readonly AlertPresenter alerts = new();

		[InitializeOnLoadMethod]
		private static void Initialize()
		{
			EditorApplication.delayCall += WatchBuilder;
			EditorWindow.windowFocusChanged += WatchBuilder;
			AssemblyReloadEvents.beforeAssemblyReload += Detach;
		}

		private static void WatchBuilder()
		{
			EditorWindow window = EditorWindow.focusedWindow;
			if (window == null || window.GetType().FullName != "Unity.UI.Builder.Builder") return;
			TemplateContainer document = window.rootVisualElement.Q<TemplateContainer>("document");
			if (document == null || document == canvas) return;

			Detach();
			canvas = document;
			canvas.RegisterCallback<DetachFromPanelEvent>(OnDetach);
			canvas.RegisterCallback<CustomStyleResolvedEvent>(OnStyleChanged);
			canvas.RegisterCallback<GeometryChangedEvent>(OnResize);
			Refresh();
		}

		private static void OnDetach(DetachFromPanelEvent evt) => Detach();

		private static void Detach()
		{
			if (canvas == null) return;
			canvas.UnregisterCallback<DetachFromPanelEvent>(OnDetach);
			canvas.UnregisterCallback<CustomStyleResolvedEvent>(OnStyleChanged);
			canvas.UnregisterCallback<GeometryChangedEvent>(OnResize);
			ClearPage();
			canvas = null;
		}

		private static void ClearPage()
		{
			alerts.Unbind();
			alerts.Hide(alerts.Current);
			navigation.Dispose();
			match?.Dispose();
			match = null;
			page = null;
		}

		private static void OnStyleChanged(CustomStyleResolvedEvent evt) => Refresh();
		private static void OnResize(GeometryChangedEvent evt) => Refresh();

		private static void Refresh()
		{
			VisualElement root = canvas.childCount > 0 ? canvas[0] : null;
			bool playerMenu = root != null && (root.ClassListContains("main-menu") ||
				root.ClassListContains("gate-panel"));
			if (!playerMenu && page == null) return;

			// The canvas survives switching documents. Keep device classes off the authored elements.
			bool touch = playerMenu && canvas.styleSheets.count > 0 &&
				canvas.styleSheets[0].name == HandheldScreenUI.TouchThemeResource;
			HandheldScreenUI.ApplyMenuLayout(canvas, canvas.layout.width, canvas.layout.height, touch);
			if (root == page) return;

			ClearPage();
			page = playerMenu ? root : null;
			if (page == null) return;

			VisualElement grid = canvas.Q("match-settings");
			if (grid != null && HasMatchControls(grid))
				match = PlayerMatchGrid.Bind(grid);
			BindNavigation();

			if (canvas.Q("demo-weapons") is VisualElement weapons && weapons.childCount == 0)
				DemoControlsBinder.PopulateWeapons(weapons,
					AssetDatabase.LoadAssetAtPath<WeaponDatabase>("Assets/Anaglyph/LaserTag/Weapons/Weapon Database.asset"));

			canvas.Query<Label>("session-address").ForEach(label => label.text = "192.0.2.10");
			canvas.Query<Label>("connect-address").ForEach(label => label.text = "192.0.2.10");
			if (canvas.Q<TextField>("ip-field") is TextField ip)
				ip.SetValueWithoutNotify("192.0.2.10");
			canvas.Query<Label>(className: "version").ForEach(version =>
			{
				if (version.GetBinding("text") != null)
					MenuCopy.SetVariable(version, "version", NetcodeManagement.GameVersion);
			});
		}

		private static void BindNavigation()
		{
			NavView session = canvas.Q<NavView>("session-nav");
			if (session != null)
			{
				NavPage destination = session.Q<NavPage>("match-session-page");
				NavPage home = session.Q<NavPage>("home-page");
				AlertPage alertPage = session.Q<AlertPage>("alert");
				if (destination != null && home != null && alertPage?.parent == session)
				{
					alerts.Bind(alertPage);
					Alert confirmation = null;
					List<Button> leaveButtons = destination.Query<Button>("leave-session-button").ToList();
					void ShowMatch(bool hosting)
					{
						confirmation = ConnectionMenu.ConfigureLeaveSession(leaveButtons, hosting, () => session.GoToRootPage(home));
						session.GoToRootPage(destination);
					}
					destination.Query<Button>("open-settings-button").ForEach(button =>
						navigation.Click(button, () => session.GoToPage("settings-page")));
					foreach (Button button in leaveButtons)
						navigation.Click(button, () => alerts.Show(confirmation));
					session.Query<Button>(className: "host-mode").ForEach(button => navigation.Click(button, () => ShowMatch(true)));
					session.Query<Button>(className: "join-submit").ForEach(button => navigation.Click(button, () => ShowMatch(false)));
				}
			}

			if (canvas.Q<NavView>("settings-nav") != null)
				SettingsMenu.BindNavigation(canvas, navigation);

			NavView matchNavigation = canvas.Q<NavView>("match-nav");
			if (match == null || matchNavigation?.Q<NavPage>(MatchObjectsBinder.PageName) is not NavPage palette) return;
			navigation.Click(match.SetupMapButton, () => matchNavigation.GoToPage(palette));
		}

		// A document can be open while controls are still being added or renamed.
		private static bool HasMatchControls(VisualElement grid) =>
			grid.Q<DetentField>("points-field") != null && grid.Q<DetentField>("end-field") != null &&
			grid.Q<DetentField>("round-time-field") != null && grid.Q<DetentField>("score-target-field") != null &&
			grid.Q<DetentField>("rounds-field") != null && grid.Q<DetentField>("damage-field") != null &&
			grid.Q<DetentField>("respawn-field") != null && grid.Q<DetentField>("bots-field") != null &&
			grid.Q<Button>("setup-map-button") != null && grid.Q<Button>("start-button") != null;
	}
}
