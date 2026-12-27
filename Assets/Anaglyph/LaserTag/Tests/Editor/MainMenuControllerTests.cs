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
		private VisualElement gateView;
		private UIToolkitPanelXRSetup panel;
		private VisualElement menu;
		private UIToolkitPanelXRSetup secretsPanel;
		private NavView session;
		private HeadsetConfiguration previousConfiguration;
		private Action accessChanged;

		[SetUp]
		public void SetUp()
		{
			root = PrefabUtility.LoadPrefabContents("Assets/Anaglyph/LaserTag/Interface/Main Menu/Menu.prefab");
			controller = root.GetComponent<MainMenuController>();
			panel = controller.GamePanel;
			gate = panel.GetComponent<GateMenu>();
			Assert.That(gate, Is.Not.Null);
			Assert.That(root.transform.Find("Gate Panel"), Is.Null);
			menu = panel.GetComponent<UIDocument>().rootVisualElement;
			gateView = menu.Q("gate-view");
			session = menu.Q<NavView>("session-nav");
			secretsPanel = (UIToolkitPanelXRSetup)Get(controller, "secretsPanel");
			previousConfiguration = HeadsetConfiguration.Instance;
			HeadsetConfiguration configuration = root.GetComponent<HeadsetConfiguration>();
			Set(configuration, "requireMenuPassword", true);
			Set(configuration, "menuPasswordHash", "test-password-hash");
			typeof(HeadsetConfiguration).GetProperty("Instance")?.SetValue(null, configuration);
			Set(controller, "gateMenu", gate);
			Set(controller, "gamePanelScale", panel.transform.localScale);
			Call(controller, "BindNavigation");
			Call(controller, "SyncSessionPage", NetcodeState.Connected);
			Set(controller, "sessionDiscoveryController", root.GetComponent<SessionDiscoveryController>());
			Set(controller, "initializedVisibility", true);
			Set(controller, "lastAccess", GateMenu.AccessState.Granted);
			Set(controller, "transitionProgress", 0.5f);
			Set(gate, "menuPanel", panel);
			Call(gate, "InitializeUI");
			Set(gate, "requiredPermissionsGranted", true);
			Set(gate, "passwordUnlocked", true);
			Call(gate, "RefreshAccess", false);
			accessChanged = () => Call(controller, "OnAccessChanged");
			gate.AccessChanged += accessChanged;
		}

		[TearDown]
		public void TearDown()
		{
			if (gate != null)
			{
				gate.AccessChanged -= accessChanged;
				Call(gate, "DisposeUI");
			}
			if (controller != null) Call(controller, "UnbindNavigation");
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
			AssertPanel(panel, false, true);
			Assert.That(gateView.style.display.value, Is.EqualTo(DisplayStyle.None));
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
			AssertPanel(panel, false, false);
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
			AssertGate("password-page");
			Call(controller, "ApplyMenuSides", panel.transform.position + panel.transform.forward);
			AssertPanel(secretsPanel, false, false);
			Assert.That(panel.transform.localPosition, Is.EqualTo(position));
		}

		[Test]
		public void SettingsReturnToTheirOriginAndDisconnectReturnsToHome()
		{
			Set(controller, "transitionProgress", 1f);
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			Call(controller, "SetVisibility", true, false);
			AssertPanel(panel, true, true);
			Assert.That(menu.Q("menu-tabs"), Is.Null);
			Assert.That(menu.Q("menu-dimmer"), Is.Null);
			Assert.That(menu.Q("menu-status"), Is.Null);
			Assert.That(session.CurrentPage.Q<NavButton>("open-settings-button").TargetPageName, Is.EqualTo("settings-page"));

			controller.SelectSettings(true);
			AssertPage("settings-page");
			session.GoBack();
			Assert.That(secretsPanel.transform.localPosition.z - panel.transform.localPosition.z, Is.EqualTo(0.01f).Within(0.0001f));
			float controlsTop = panel.PanelCenterInLocalUnits.y + panel.ContentSizeInLocalUnits.y * 0.5f;
			Assert.That(panel.transform.localPosition.y + controlsTop * panel.transform.localScale.y,
				Is.EqualTo(secretsPanel.transform.localPosition.y + secretsPanel.EdgeHeightAbovePivot(1)).Within(0.0001f));
			Assert.That(Vector3.Dot(secretsPanel.transform.forward, panel.transform.forward), Is.EqualTo(-1f).Within(0.0001f));
			AssertPage("home-page");
			AssertMenuSides();
			Vector3 position = panel.transform.localPosition;
			Assert.That(position.x, Is.Zero);

			Call(controller, "OnNetworkStateChanged", NetcodeState.Connected);
			Assert.That(controller.IsVisible, Is.False, "An automatic join closes the menu.");
			AssertPage("match-session-page");
			Set(gate, "passwordUnlocked", true);
			Call(gate, "RefreshAccess", false);
			Call(controller, "SetVisibility", true, false);
			AssertPanel(panel, true, true);
			Assert.That(panel.transform.localPosition, Is.EqualTo(position));

			AssertMenuSides();
			controller.SelectSettings(true);
			AssertPage("settings-page");
			AssertMenuSides();
			Assert.That(session.History.Count, Is.EqualTo(2));
			controller.SelectSettings(false);
			AssertPage("match-session-page");
			controller.SelectSettings(true);
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			AssertPanel(panel, true, true);
			AssertPage("home-page");

			session.GoToPage("manual-connect-page");
			Call(controller, "OnNetworkStateChanged", NetcodeState.Connecting);
			Call(controller, "OnNetworkStateChanged", NetcodeState.Connected);
			Assert.That(controller.IsVisible, Is.True);
			AssertPage("match-session-page");
			Assert.That(session.History.Count, Is.EqualTo(1));
			session.GoBack();
			AssertPage("match-session-page");
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			AssertPage("home-page");
		}

		private void AssertGate(string page)
		{
			AssertPanel(panel, true, true);
			Assert.That(controller.SessionVisible, Is.False);
			Assert.That(gateView.style.display.value, Is.EqualTo(DisplayStyle.Flex));
			Assert.That(gateView.Q<NavView>().CurrentPage.name, Is.EqualTo(page));
			Assert.That(menu.Q("connection-view").style.display.value, Is.EqualTo(DisplayStyle.None));
			Assert.That(NavView.TryGoBackIn(gateView), Is.False);
		}

		private void AssertMenuSides()
		{
			Transform front = panel.transform;
			Call(controller, "ApplyMenuSides", front.position + front.forward);
			AssertPanel(secretsPanel, true, true);
			Call(controller, "ApplyMenuSides", front.position - front.forward);
			AssertPanel(secretsPanel, false, false);
		}

		private void AssertPage(string page)
		{
			Assert.That(session.CurrentPage.name, Is.EqualTo(page));
			Assert.That(controller.SettingsSelected, Is.EqualTo(page == "settings-page"));
			Assert.That(controller.MatchSelected, Is.EqualTo(page == "match-session-page"));
		}

		[Test]
		public void OpeningSettingsReturnsTheHandPanelToTheCenter()
		{
			Set(controller, "transitionProgress", 1f);
			Call(controller, "SetVisibility", true, false);
			int changes = 0;
			controller.GamePanelOnHandChanged += () => changes++;

			controller.SetGamePanelOnHand(true);
			Assert.That(changes, Is.EqualTo(1));
			AssertPanel(panel, true, true);
			controller.SelectSettings(true);
			Assert.That(controller.GamePanelOnHand, Is.False);
			Assert.That(changes, Is.EqualTo(2));
			AssertPage("settings-page");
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
			AssertPage("match-session-page");
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			AssertPage("home-page");
		}

		[Test]
		public void PermissionLossIsHandledByControllerAndDismissalStaysClosed()
		{
			Set(gate, "requiredPermissionsGranted", false);
			Call(gate, "RefreshAccess", false);
			Assert.That(controller.IsVisible, Is.True);
			AssertGate("permissions-page");
			Call(controller, "SetVisibility", false, false);
			Set(controller, "transitionProgress", 0f);
			Call(controller, "ApplyPanelVisibility");
			Call(gate, "RefreshAccess", false);
			Assert.That(controller.IsVisible, Is.False);
			AssertPanel(panel, false, false);
		}

		[TestCase(-0.01f, true)]
		[TestCase(0f, true)]
		[TestCase(0.01f, false)]
		public void WalkingAwayClosesOnlyBeyondTheConfiguredDistance(float offset, bool remainsVisible)
		{
			float distance = (float)Get(controller, "autoCloseDistance") + offset;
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
