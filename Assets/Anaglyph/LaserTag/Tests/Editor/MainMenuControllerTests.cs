using System;
using System.Linq;
using System.Reflection;
using Anaglyph.LaserTag.Interface;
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
		private UIToolkitPanelXRSetup[] panels;
		private HeadsetConfiguration previousConfiguration;
		private Action accessChanged;

		[SetUp]
		public void SetUp()
		{
			root = PrefabUtility.LoadPrefabContents("Assets/Anaglyph/LaserTag/Interface/Main Menu/Menu.prefab");
			controller = root.GetComponent<MainMenuController>();
			gate = root.GetComponentInChildren<GateMenu>(true);
			gatePanel = gate.GetComponent<UIToolkitPanelXRSetup>();
			panels = new[] { controller.ConnectionPanel, controller.GamePanel, controller.SettingsPanel };
			previousConfiguration = HeadsetConfiguration.Instance;
			HeadsetConfiguration configuration = root.GetComponent<HeadsetConfiguration>();
			Set(configuration, "requireMenuPassword", true);
			Set(configuration, "menuPasswordHash", "test-password-hash");
			typeof(HeadsetConfiguration).GetProperty("Instance")?.SetValue(null, configuration);
			Set(controller, "gateMenu", gate);
			Set(controller, "gatePanel", gatePanel);
			Set(controller, "inSession", true);
			Set(controller, "gamePanelPresence", 1f);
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
			foreach (var panel in panels) AssertPanel(panel, false, true);
			Set(controller, "transitionLength", 0f);
			Call(controller, "Update");
			Assert.That(controller.IsClosing, Is.False);
			foreach (var panel in panels) AssertPanel(panel, false, false);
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
			foreach (var panel in panels) AssertPanel(panel, false, false);
		}

		[Test]
		public void ReopeningDuringClosePreservesProgressAndShowsPasswordGate()
		{
			Call(controller, "SetVisibility", true, false);
			var positions = panels.Select(p => p.transform.localPosition).ToArray();
			Call(controller, "SetVisibility", false, false);
			Call(controller, "SetVisibility", true, false);
			Assert.That(Get(controller, "transitionProgress"), Is.EqualTo(0.5f));
			Assert.That(controller.IsClosing, Is.False);
			AssertPanel(gatePanel, true, true);
			for (int i = 0; i < panels.Length; i++)
			{
				AssertPanel(panels[i], false, false);
				Assert.That(panels[i].transform.localPosition, Is.EqualTo(positions[i]));
			}
		}

		[Test]
		public void GamePanelIsShownOnlyInASessionAndTheOthersCloseTheGap()
		{
			const int game = 1;
			Set(controller, "inSession", false);
			Set(controller, "gamePanelPresence", 0f);
			Set(controller, "transitionProgress", 1f);
			Call(controller, "SetVisibility", true, false);
			Call(controller, "ApplyPanelLayout");
			AssertPanel(panels[game], false, false);
			AssertPanel(panels[0], true, true);
			AssertPanel(panels[2], true, true);
			Assert.That(controller.IsPanelAvailable(controller.GamePanel), Is.False);
			float gapWithoutGame = panels[2].transform.localPosition.x - panels[0].transform.localPosition.x;
			Assert.That(panels[0].transform.localPosition.x, Is.EqualTo(-panels[2].transform.localPosition.x).Within(1e-4f),
				"Out of a session the center is between the two panels.");

			Call(controller, "OnNetworkStateChanged", NetcodeState.Connected);
			Assert.That(controller.IsVisible, Is.False, "Joining a session closes the menu.");
			Set(controller, "transitionProgress", 1f);
			Set(gate, "passwordUnlocked", true);
			Call(gate, "RefreshAccess", false);
			Call(controller, "SetVisibility", true, false);
			AssertPanel(panels[game], true, true);
			Set(controller, "gamePanelPresence", 1f);
			Call(controller, "ApplyPanelLayout");
			Assert.That(panels[game].transform.localPosition.x, Is.EqualTo(0).Within(1e-4f));
			Assert.That(panels[2].transform.localPosition.x - panels[0].transform.localPosition.x, Is.GreaterThan(gapWithoutGame * 1.5f));
			Assert.That(gatePanel.transform.localPosition.x, Is.EqualTo(0).Within(1e-4f));

			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			AssertPanel(panels[game], false, true);
			Set(controller, "gamePanelPresence", 0f);
			Call(controller, "ApplyPanelVisibility");
			AssertPanel(panels[game], false, false);
		}

		[Test]
		public void GamePanelOnTheHandSendsTheOtherPanelsAwayUntilItReturns()
		{
			const int game = 1;
			Set(controller, "inSession", true);
			Set(controller, "gamePanelPresence", 1f);
			Set(controller, "transitionProgress", 1f);
			Call(controller, "SetVisibility", true, false);
			int changes = 0;
			controller.GamePanelOnHandChanged += () => changes++;

			controller.SetGamePanelOnHand(true);
			Assert.That(controller.GamePanelOnHand, Is.True);
			Assert.That(changes, Is.EqualTo(1));
			AssertPanel(panels[game], true, true);
			AssertPanel(panels[0], false, true);
			AssertPanel(panels[2], false, true);
			Set(controller, "gamePanelOnHandProgress", 0.5f);
			Set(controller, "otherPanelsAwayProgress", 1f);
			Call(controller, "ApplyPanelVisibility");
			AssertPanel(panels[game], true, true);
			// the other panels are gone before the game panel's jump ends
			AssertPanel(panels[0], false, false);
			AssertPanel(panels[2], false, false);

			controller.SetGamePanelOnHand(false);
			Assert.That(changes, Is.EqualTo(2));
			AssertPanel(panels[0], true, true);
			AssertPanel(panels[2], true, true);
		}

		[Test]
		public void ClosingImmediatelyFromTheHandSkipsBothAnimations()
		{
			Set(controller, "inSession", true);
			Set(controller, "gamePanelPresence", 1f);
			Set(controller, "transitionProgress", 1f);
			Call(controller, "SetVisibility", true, false);
			controller.SetGamePanelOnHand(true);
			Set(controller, "gamePanelOnHandProgress", 1f);
			Set(controller, "otherPanelsAwayProgress", 1f);

			controller.CloseImmediately();
			Assert.That(controller.IsVisible, Is.False);
			Assert.That(controller.IsClosing, Is.False);
			Assert.That(controller.GamePanelOnHand, Is.False);
			Assert.That(Get(controller, "gamePanelOnHandProgress"), Is.EqualTo(0f));
			Assert.That(Get(controller, "otherPanelsAwayProgress"), Is.EqualTo(0f));
			foreach (var panel in panels) AssertPanel(panel, false, false);
		}

		[Test]
		public void PhoneLeavesTheGamePanelWhenTheSessionEnds()
		{
			controller.ShowOnScreen(controller.GamePanel);
			Assert.That(controller.ScreenPanel, Is.SameAs(controller.GamePanel));
			Call(controller, "OnNetworkStateChanged", NetcodeState.Disconnected);
			Assert.That(controller.ScreenPanel, Is.SameAs(controller.ConnectionPanel));
			controller.ScreenPanel = controller.GamePanel;
			Assert.That(controller.ScreenPanel, Is.SameAs(controller.ConnectionPanel), "The game panel is not available out of a session.");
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
			var ui = panel.GetComponent<UIDocument>().rootVisualElement;
			Assert.That(ui.style.display.value, Is.EqualTo(rendered ? DisplayStyle.Flex : DisplayStyle.None));
			Assert.That(ui.enabledSelf, Is.True, "Closing must not apply disabled styling.");
		}

		private static object Get(object target, string field) => target.GetType().GetField(field, Private).GetValue(target);
		private static void Set(object target, string field, object value) => target.GetType().GetField(field, Private).SetValue(target, value);
		private static void Call(object target, string method, params object[] args) => target.GetType().GetMethod(method, Private).Invoke(target, args);
	}
}
