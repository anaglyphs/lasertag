using System;
using System.Reflection;
using Anaglyph.LaserTag.Interface;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Tests
{
	public class MainMenuControllerTests
	{
		private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
		private GameObject root;
		private MainMenuController controller;
		private GateMenu gate;
		private UIToolkitPanelXRSetup gatePanel;
		private UIToolkitPanelXRSetup panel;
		private VisualElement menu;
		private UIToolkitPanelXRSetup tabsPanel;
		private UIToolkitPanelXRSetup secretsPanel;
		private VisualElement tabs;
		private NavView session;
		private HeadsetConfiguration previousConfiguration;
		private Action accessChanged;

		[SetUp]
		public void SetUp()
		{
			root = PrefabUtility.LoadPrefabContents("Assets/Anaglyph/LaserTag/Interface/Main Menu/Menu.prefab");
			controller = root.GetComponent<MainMenuController>();
			gate = root.GetComponentInChildren<GateMenu>(true);
			gatePanel = gate.GetComponent<UIToolkitPanelXRSetup>();
			panel = controller.GamePanel;
			menu = panel.GetComponent<UIDocument>().rootVisualElement;
			session = menu.Q<NavView>("session-nav");
			tabsPanel = (UIToolkitPanelXRSetup)Get(controller, "tabsPanel");
			secretsPanel = (UIToolkitPanelXRSetup)Get(controller, "secretsPanel");
			tabs = tabsPanel.GetComponent<UIDocument>().rootVisualElement.Q("menu-tabs");
			previousConfiguration = HeadsetConfiguration.Instance;
			HeadsetConfiguration configuration = root.GetComponent<HeadsetConfiguration>();
			Set(configuration, "requireMenuPassword", true);
			Set(configuration, "menuPasswordHash", "test-password-hash");
			typeof(HeadsetConfiguration).GetProperty("Instance")?.SetValue(null, configuration);
			Set(controller, "gateMenu", gate);
			Set(controller, "gatePanel", gatePanel);
			Set(controller, "gamePanelScale", panel.transform.localScale);
			Call(controller, "BindTabs");
			Call(controller, "SyncSessionPage", NetcodeState.Connected);
			Call(controller, "RefreshTabs");
			Set(controller, "sessionDiscoveryController", root.GetComponent<SessionDiscoveryController>());
			Set(controller, "initializedVisibility", true);
			Set(controller, "lastAccess", GateMenu.AccessState.Granted);
			Set(controller, "transitionProgress", 0.5f);
			Set(gate, "gatePanel", gatePanel);
			Set(gate, "requiredPermissionsGranted", true);
			Set(gate, "passwordUnlocked", true);
			Call(gate, "RefreshAccess", false);
			accessChanged = () => Call(controller, "OnAccessChanged");
			gate.AccessChanged += accessChanged;
		}

		[TearDown]
		public void TearDown()
		{
			if (gate != null) gate.AccessChanged -= accessChanged;
			if (controller != null) Call(controller, "UnbindTabs");
			typeof(HeadsetConfiguration).GetProperty("Instance")?.SetValue(null, previousConfiguration);
			if (root != null) PrefabUtility.UnloadPrefabContents(root);
		}

		[Test]
		public void ClosingKeepsCurrentPanelsOpaqueAndRelocksAccess()
		{
			Call(controller, "SetVisibility", true, false);
			Call(controller, "SetVisibility", false, false);
			Assert.That(controller.IsVisible, Is.False);
			Assert.That(controller.IsClosing, Is.True);
			Assert.That(gate.Access, Is.EqualTo(GateMenu.AccessState.Password));
			AssertPanel(gatePanel, false, false);
			AssertPanel(panel, false, true);
			AssertPanel(tabsPanel, false, true);
			Set(controller, "transitionLength", 0f);
			Call(controller, "Update");
			Assert.That(controller.IsClosing, Is.False);
			AssertPanel(panel, false, false);
		}

		[Test]
		public void AccessChangesWhileClosedDoNotOpenAnyPanel()
		{
			Set(controller, "transitionProgress", 0f);
			gate.ResetPasswordAccess();
			Assert.That(controller.IsVisible, Is.False);
			AssertPanel(gatePanel, false, false);
			Set(gate, "passwordUnlocked", true);
			Call(gate, "RefreshAccess", false);
			Assert.That(controller.IsVisible, Is.False);
			AssertPanel(panel, false, false);
		}

		[Test]
		public void ReopeningDuringClosePreservesProgressAndShowsPasswordGate()
		{
			Call(controller, "SetVisibility", true, false);
			Vector3 position = panel.transform.localPosition;
			Call(controller, "SetVisibility", false, false);
			Call(controller, "SetVisibility", true, false);
			Assert.That(Get(controller, "transitionProgress"), Is.EqualTo(0.5f));
			Assert.That(controller.IsClosing, Is.False);
			AssertPanel(gatePanel, true, true);
			AssertPanel(panel, false, false);
			Call(controller, "ApplyMenuSides", panel.transform.position + panel.transform.forward);
			AssertPanel(secretsPanel, false, false);
			AssertPanel(tabsPanel, false, false);
			Assert.That(panel.transform.localPosition, Is.EqualTo(position));
		}

		[Test]
		public void SessionNavigationReturnsToConnectAndKeepsTabsBehindThePanel()
		{
			Set(controller, "transitionProgress", 1f);
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			Call(controller, "SetVisibility", true, false);
			AssertPanel(panel, true, true);
			AssertPanel(tabsPanel, true, true);
			Assert.That(tabs.childCount, Is.EqualTo(2));
			Assert.That(tabsPanel.transform.localPosition.z - panel.transform.localPosition.z, Is.EqualTo(0.01f).Within(0.0001f));
			Assert.That(secretsPanel.transform.localPosition, Is.EqualTo(panel.transform.localPosition + Vector3.forward * 0.01f));
			Assert.That(Vector3.Dot(secretsPanel.transform.forward, panel.transform.forward), Is.EqualTo(-1f).Within(0.0001f));
			Assert.That(tabsPanel.transform.localPosition.y + tabsPanel.EdgeHeightAbovePivot(1),
				Is.GreaterThan(panel.EdgeHeightAbovePivot(-1)));
			AssertView("connection-view");
			AssertMenuSides();
			Vector3 position = panel.transform.localPosition;
			Assert.That(position.x, Is.Zero);

			Call(controller, "OnNetworkStateChanged", NetcodeState.Connected);
			Assert.That(controller.IsVisible, Is.False, "An automatic join closes the menu.");
			AssertView("match-view");
			Set(gate, "passwordUnlocked", true);
			Call(gate, "RefreshAccess", false);
			Call(controller, "SetVisibility", true, false);
			AssertPanel(panel, true, true);
			Assert.That(panel.transform.localPosition, Is.EqualTo(position));

			AssertMenuSides();
			controller.SelectSettings(true);
			AssertView("settings-view");
			AssertMenuSides();
			Assert.That(session.CurrentPage.name, Is.EqualTo("match-session-page"));
			controller.SelectSettings(false);
			AssertView("match-view");
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			AssertPanel(panel, true, true);
			AssertView("connection-view");

			session.GoToPage("manual-connect-page");
			Call(controller, "OnNetworkStateChanged", NetcodeState.Connecting);
			Call(controller, "OnNetworkStateChanged", NetcodeState.Connected);
			Assert.That(controller.IsVisible, Is.True);
			AssertView("match-view");
			Assert.That(session.History.Count, Is.EqualTo(2));
			session.GoBack();
			Assert.That(session.CurrentPage.name, Is.EqualTo("home-page"));
		}

		private void AssertMenuSides()
		{
			Transform front = panel.transform;
			Call(controller, "ApplyMenuSides", front.position + front.forward);
			AssertPanel(tabsPanel, false, false);
			AssertPanel(secretsPanel, true, true);
			Call(controller, "ApplyMenuSides", front.position - front.forward);
			AssertPanel(tabsPanel, true, true);
			AssertPanel(secretsPanel, false, false);
		}

		private void AssertView(string selected)
		{
			bool settings = selected == "settings-view";
			Assert.That(menu.Q("connection-view").ClassListContains("game-menu-hidden"), Is.EqualTo(settings));
			Assert.That(menu.Q("settings-view").ClassListContains("game-menu-hidden"), Is.EqualTo(!settings));
			Assert.That(tabs.Q("session-tab").ClassListContains("game-menu-tab-selected"), Is.EqualTo(!settings));
			Assert.That(tabs.Q("settings-tab").ClassListContains("game-menu-tab-selected"), Is.EqualTo(settings));
			if (!settings) Assert.That(session.CurrentPage.name,
				Is.EqualTo(selected == "match-view" ? "match-session-page" : "home-page"));
		}

		[Test]
		public void HandPaletteHidesTabsUntilItReturns()
		{
			Set(controller, "transitionProgress", 1f);
			Call(controller, "SetVisibility", true, false);
			int changes = 0;
			controller.GamePanelOnHandChanged += () => changes++;

			controller.SetGamePanelOnHand(true);
			Assert.That(changes, Is.EqualTo(1));
			AssertPanel(panel, true, true);
			AssertPanel(tabsPanel, false, false);
			controller.SelectSettings(true);
			AssertView("match-view");

			controller.SetGamePanelOnHand(false);
			Assert.That(changes, Is.EqualTo(2));
			AssertPanel(tabsPanel, true, true);
			AssertPanel(panel, true, true);
		}

		[Test]
		public void ClosingImmediatelyFromTheHandSkipsBothAnimations()
		{
			Set(controller, "transitionProgress", 1f);
			Call(controller, "SetVisibility", true, false);
			controller.SetGamePanelOnHand(true);
			Set(controller, "gamePanelOnHandProgress", 1f);

			controller.CloseImmediately();
			Assert.That(controller.IsVisible, Is.False);
			Assert.That(controller.IsClosing, Is.False);
			Assert.That(controller.GamePanelOnHand, Is.False);
			Assert.That(Get(controller, "gamePanelOnHandProgress"), Is.EqualTo(0f));
			AssertPanel(panel, false, false);
		}

		[Test]
		public void PhoneLeavesTheGamePanelWhenTheSessionEnds()
		{
			controller.ShowOnScreen();
			AssertView("match-view");
			AssertPanel(tabsPanel, false, false);
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			AssertView("connection-view");
		}

		[Test]
		public void PermissionLossIsHandledByControllerAndDismissalStaysClosed()
		{
			Set(gate, "requiredPermissionsGranted", false);
			Call(gate, "RefreshAccess", false);
			Assert.That(controller.IsVisible, Is.True);
			AssertPanel(gatePanel, true, true);
			Call(controller, "SetVisibility", false, false);
			Set(controller, "transitionProgress", 0f);
			Call(controller, "ApplyPanelVisibility");
			Call(gate, "RefreshAccess", false);
			Assert.That(controller.IsVisible, Is.False);
			AssertPanel(gatePanel, false, false);
		}

		[TestCase(4.99f, true)]
		[TestCase(5f, true)]
		[TestCase(5.01f, false)]
		public void WalkingAwayClosesOnlyBeyondFiveMeters(float distance, bool remainsVisible)
		{
			Call(controller, "SetVisibility", true, false);
			Call(controller, "CheckAutoCloseDistance", root.transform.position + new Vector3(distance, 2f, 0));
			Assert.That(controller.IsVisible, Is.EqualTo(remainsVisible));
			Assert.That(controller.IsClosing, Is.EqualTo(!remainsVisible));
			if (!remainsVisible)
				Assert.That(gate.Access, Is.EqualTo(GateMenu.AccessState.Password));
		}

		private static void AssertPanel(UIToolkitPanelXRSetup panel, bool visible, bool rendered)
		{
			Assert.That(panel.IsVisible, Is.EqualTo(visible));
			Assert.That(panel.GetComponent<BoxCollider>().enabled, Is.EqualTo(visible));
			VisualElement ui = panel.GetComponent<UIDocument>().rootVisualElement;
			Assert.That(ui.style.display.value, Is.EqualTo(rendered ? DisplayStyle.Flex : DisplayStyle.None));
			Assert.That(ui.enabledSelf, Is.True, "Closing must not apply disabled styling.");
		}

		private static object Get(object target, string field) => target.GetType().GetField(field, Private).GetValue(target);
		private static void Set(object target, string field, object value) => target.GetType().GetField(field, Private).SetValue(target, value);
		private static void Call(object target, string method, params object[] args) => target.GetType().GetMethod(method, Private).Invoke(target, args);
	}
}
