using System;
using Anaglyph.Debugging;
using Anaglyph.InGameConsole;
using Anaglyph.LaserTag.Player;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using Anaglyph.VariableObjects;
using Anaglyph.XR.PassthroughCamera;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR.Input;
using Anaglyph.XR.SharedSpaces;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	[DefaultExecutionOrder(100)]
	public class SettingsMenu : MonoBehaviour
	{
		[SerializeField] private BoolObject healthPassthroughTintSetting;
		[SerializeField] private BoolObject lightEffectsSetting;

		private readonly UIEventBindings bindings = new();

		private NavView sessionNavigation;
		private NavView navView;
		private NavPage consolePage;
		private InGameConsoleView consoleView;
		private Toggle debugModeToggle;
		private Toggle showDebugMeshToggle;
		private PlayerMasks recordingSource;
		private Button startRecording, stopRecording;
		private Label recordingStatus;
		private DemoControlsBinder demoControls;
		private Slider debugMeshOpacitySlider;
		private RadioButtonGroup sightingModeRadio;
		private Toggle sightingRawTrackingToggle;
		private Toggle sightingRightEyeToggle;
		private Label sightingStatus;
		private Toggle healthPassthroughTintToggle;
		private Toggle lightEffectsToggle;
		private Label provisioningStatus;
		private Button unprovisionButton;
		private Button provisioningSidebarButton, provisioningListButton;
		private Button dominantEyeLeftButton, dominantEyeRightButton;
		private Button dominantHandLeftButton, dominantHandRightButton;
		private Label dominantEyeValue, dominantHandValue;
		private bool showDebugMesh;
		private MainMenuController menu;

		private void Awake()
		{
			menu = GetComponentInParent<MainMenuController>();
		}

		private void InitializeUI()
		{
			UIDocument document = GetComponent<UIDocument>();
			VisualElement root = document?.rootVisualElement;
			if (root == null)
				throw new InvalidOperationException(
					"SettingsMenu requires an enabled UIDocument with a visual tree.");

			// must happen before anything subscribes to Button.clicked
			root = Require<VisualElement>(root, "settings-view");
			root.MakeButtonsActOnPress();

			sessionNavigation = root.GetFirstAncestorOfType<NavView>();
			bindings.Navigation(sessionNavigation, HandleSessionPageChanged);
			BindNavigation(root, bindings);
			navView = NavView.RequireIn(root);
			// Sliding the full-width page would carry the controls across the XR sidebar.
			navView.CreatePageTransition = (previous, next) => menu.OnScreen
				? null : progress => MenuWordTransition.Fade(previous, next, progress);
			consolePage = sessionNavigation.GetPage("console-page");

			// the console only processes log messages while its page is on screen
			consoleView = new InGameConsoleView(consolePage);

			dominantEyeLeftButton = Require<Button>(root, "dominant-eye-left-button");
			dominantEyeRightButton = Require<Button>(root, "dominant-eye-right-button");
			dominantHandLeftButton = Require<Button>(root, "dominant-hand-left-button");
			dominantHandRightButton = Require<Button>(root, "dominant-hand-right-button");
			dominantEyeValue = Require<Label>(root, "dominant-eye-value");
			dominantHandValue = Require<Label>(root, "dominant-hand-value");
			bindings.Click(dominantEyeLeftButton, () => Dominance.Eye = Handedness.Left);
			bindings.Click(dominantEyeRightButton, () => Dominance.Eye = Handedness.Right);
			bindings.Click(dominantHandLeftButton, () => Dominance.Hand = Handedness.Left);
			bindings.Click(dominantHandRightButton, () => Dominance.Hand = Handedness.Right);

			debugModeToggle = Require<Toggle>(root, "debug-mode-toggle");
			showDebugMeshToggle = Require<Toggle>(root, "show-debug-mesh-toggle");

			bindings.Value(debugModeToggle,
				change => AnaglyphDebugging.SetDebugMode(change.newValue));
			bindings.Value(showDebugMeshToggle, change =>
			{
				showDebugMesh = change.newValue;
				if (EnvMesher.Instance != null)
					EnvMesher.Instance.SetChunksVisible(showDebugMesh);
			});
			showDebugMeshToggle.SetValueWithoutNotify(showDebugMesh);

			debugMeshOpacitySlider = Require<Slider>(root, "debug-mesh-opacity-slider");
			bindings.Value(debugMeshOpacitySlider,
				change => EnvMesher.DebugMeshOpacity = change.newValue);
			debugMeshOpacitySlider.SetValueWithoutNotify(EnvMesher.DebugMeshOpacity);

			sightingModeRadio = Require<RadioButtonGroup>(root, "sighting-mode-radio");
			sightingRawTrackingToggle = Require<Toggle>(root, "sighting-raw-tracking-toggle");
			sightingRightEyeToggle = Require<Toggle>(root, "sighting-right-eye-toggle");
			sightingStatus = Require<Label>(root, "sighting-status");
			bindings.Value(sightingModeRadio,
				change => AlignmentSightingTool.Mode = (AlignmentSightingTool.ToolMode)change.newValue);
			bindings.Value(sightingRawTrackingToggle,
				change => AlignmentSightingTool.ShowRawTracking = change.newValue);
			bindings.Value(sightingRightEyeToggle,
				change => AlignmentSightingTool.CrosshairInRightEye = change.newValue);
			bindings.Click(Require<Button>(root, "sighting-clear-button"), AlignmentSightingTool.ClearMarkers);

			Toggle forceCamera2Toggle = Require<Toggle>(root, "force-camera2-toggle");
			bindings.Value(forceCamera2Toggle, change => PassthroughFrames.ForceCamera2 = change.newValue);
			forceCamera2Toggle.SetValueWithoutNotify(PassthroughFrames.ForceCamera2);

			bool canRecord = PlayerMasks.RecordingSupported;
			Require<Button>(root, "mask-recording-button").style.display = canRecord ? DisplayStyle.Flex : DisplayStyle.None;
			if (canRecord)
			{
				NavPage page = navView.GetPage("mask-recording-page");
				startRecording = Require<Button>(page, "start-mask-recording");
				stopRecording = Require<Button>(page, "stop-mask-recording");
				recordingStatus = Require<Label>(page, "mask-recording-status");
				bindings.Click(startRecording, ToggleRecording);
				bindings.Click(stopRecording, ToggleRecording);
				bindings.Navigation(navView, HandleRecordingPage);
				HandleRecordingPage(navView.CurrentPage);
			}

			if (Debug.isDebugBuild)
				demoControls = new DemoControlsBinder(navView.GetPage("demo-page"));
			else
			{
				Require<Button>(root, "demo-button").style.display = DisplayStyle.None;
				Require<VisualElement>(root, "alignment-sighting-button").style.display = DisplayStyle.None;
				forceCamera2Toggle.style.display = DisplayStyle.None;
			}

			healthPassthroughTintToggle =
				Require<Toggle>(root, "health-passthrough-tint-toggle");
			lightEffectsToggle = Require<Toggle>(root, "light-effects-toggle");
			provisioningStatus = Require<Label>(root, "provisioning-status");
			unprovisionButton = Require<Button>(root, "unprovision-headset-button");
			provisioningSidebarButton = Require<Button>(Require<VisualElement>(root, "settings-sidebar"), "operator-provisioning-button");
			provisioningListButton = Require<Button>(Require<VisualElement>(root, "settings-list"), "operator-provisioning-button");
			bindings.Click(unprovisionButton, UnprovisionHeadset);

			bindings.Value(healthPassthroughTintToggle,
				change => healthPassthroughTintSetting.Value = change.newValue);
			bindings.Value(lightEffectsToggle,
				change => lightEffectsSetting.Value = change.newValue);

			root.Query<Label>(className: "version").ForEach(version =>
				MenuCopy.SetVariable(version, "version", NetcodeManagement.GameVersion));
		}

		internal static void BindNavigation(VisualElement root, UIEventBindings bindings)
		{
			NavView details = Require<NavView>(root, "settings-nav");
			VisualElement sidebar = Require<VisualElement>(root, "settings-sidebar");
			VisualElement list = Require<VisualElement>(root, "settings-list");
			NavView session = details.GetFirstAncestorOfType<NavView>();
			if (session != null)
				bindings.Click(Require<Button>(root, "console-button"), () => session.GoToPage("console-page"));
			bindings.Navigation(details, UpdateSidebar);
			UpdateSidebar(details.CurrentPage);

			void UpdateSidebar(NavPage page)
			{
				sidebar.EnableInClassList("settings-sidebar--hidden", page != null && !page.ClassListContains("settings-section"));
			}

			bindings.Click(Require<Button>(root, "settings-back-button"), () =>
			{
				if (details.CanGoBack)
					details.GoBack();
				else
					session?.GoBack();
			});

			BindCategory("dominance-button", details.FirstPageName);
			BindCategory("graphics-button", "graphics-page");
			BindCategory("debugging-button", "debugging-page");
			BindCategory("about-button", "about-page");
			BindCategory("operator-provisioning-button", "operator-provisioning-page");

			void BindCategory(string buttonName, string pageName)
			{
				NavPage page = details.GetPage(pageName);
				bindings.Click(Require<Button>(sidebar, buttonName), () => details.GoToRootPage(page));
				bindings.Click(Require<Button>(list, buttonName), page.NavigateHere);
			}
		}

		private void OnEnable()
		{
			InitializeUI();
			MenuCopy.Changed += RefreshHeadsetConfiguration;
			MenuCopy.Changed += OnDominanceChanged;

			AnaglyphDebugging.DebugModeChanged += OnDebugModeChanged;
			AlignmentSightingTool.Changed += OnSightingChanged;
			healthPassthroughTintSetting.Changed += OnHealthPassthroughTintChanged;
			lightEffectsSetting.Changed += OnLightEffectsChanged;
			menu.SessionVisibilityChanged += OnSessionVisibilityChanged;
			HeadsetConfiguration.Changed += RefreshHeadsetConfiguration;
			Dominance.Changed += OnDominanceChanged;

			UpdateConsoleVisible();
			OnDebugModeChanged(AnaglyphDebugging.DebugMode);
			OnSightingChanged();
			OnHealthPassthroughTintChanged(healthPassthroughTintSetting.Value);
			OnLightEffectsChanged(lightEffectsSetting.Value);
			RefreshHeadsetConfiguration();
			OnDominanceChanged();
		}

		private void OnDisable()
		{
			HandleRecordingPage(null);
			bindings.Dispose();
			MenuCopy.Changed -= RefreshHeadsetConfiguration;
			MenuCopy.Changed -= OnDominanceChanged;
			AnaglyphDebugging.DebugModeChanged -= OnDebugModeChanged;
			AlignmentSightingTool.Changed -= OnSightingChanged;
			healthPassthroughTintSetting.Changed -= OnHealthPassthroughTintChanged;
			lightEffectsSetting.Changed -= OnLightEffectsChanged;
			if (menu != null) menu.SessionVisibilityChanged -= OnSessionVisibilityChanged;
			HeadsetConfiguration.Changed -= RefreshHeadsetConfiguration;
			Dominance.Changed -= OnDominanceChanged;
			if (navView != null)
				navView.CreatePageTransition = null;
			navView = null;

			consoleView?.Dispose();
			consoleView = null;
			demoControls?.Dispose();
			demoControls = null;
			consolePage = null;
		}

		private void HandleRecordingPage(NavPage page)
		{
			if (recordingSource) recordingSource.RecordingChanged -= RefreshRecording;
			recordingSource = null;
			if (page?.name != "mask-recording-page") return;
			recordingSource = PlayerMasks.Instance;
			if (recordingSource) recordingSource.RecordingChanged += RefreshRecording;
			RefreshRecording();
		}

		private void ToggleRecording()
		{
			if (recordingSource) recordingSource.ToggleRecording();
		}

		private void RefreshRecording()
		{
			bool recording = PlayerMasks.Recording != null;
			bool available = recordingSource && recordingSource.isActiveAndEnabled;
			startRecording.SetEnabled(available);
			startRecording.style.display = recording ? DisplayStyle.None : DisplayStyle.Flex;
			stopRecording.style.display = recording ? DisplayStyle.Flex : DisplayStyle.None;
			recordingStatus.text = available ? recordingSource.RecordingStatus ?? "" : "Player masks unavailable";
		}

		private void OnSessionVisibilityChanged(bool visible)
		{
			UpdateConsoleVisible();
		}

		private void HandleSessionPageChanged(NavPage page)
		{
			// A modal covers Settings without removing it from the navigation history.
			if (!menu.SettingsSelected && page == sessionNavigation.History[^1] && navView.History.Count > 1)
				navView.GoToPage(navView.History[0]);
			UpdateConsoleVisible();
		}

		// redrawing the log is expensive, so the console only listens while it is on screen
		private void UpdateConsoleVisible()
		{
			consoleView?.SetVisible(menu.SessionVisible && sessionNavigation.CurrentPage == consolePage);
		}

		private void OnDebugModeChanged(bool enabled)
		{
			debugModeToggle.SetValueWithoutNotify(enabled);
		}

		// a debugging tool: the status reports its readings verbatim, unlocalized
		private void OnSightingChanged()
		{
			sightingModeRadio.SetValueWithoutNotify((int)AlignmentSightingTool.Mode);
			sightingRawTrackingToggle.SetValueWithoutNotify(AlignmentSightingTool.ShowRawTracking);
			sightingRightEyeToggle.SetValueWithoutNotify(AlignmentSightingTool.CrosshairInRightEye);
			sightingStatus.text = AlignmentSightingTool.Status;
		}

		private void OnDominanceChanged()
		{
			const string selected = "option--selected";
			string left = MenuCopy.Get("SettingsMenu", "dominance.left");
			string right = MenuCopy.Get("SettingsMenu", "dominance.right");
			dominantEyeValue.text = Dominance.Eye == Handedness.Left ? left : right;
			dominantHandValue.text = Dominance.Hand == Handedness.Left ? left : right;
			dominantEyeLeftButton.EnableInClassList(selected, Dominance.Eye == Handedness.Left);
			dominantEyeRightButton.EnableInClassList(selected, Dominance.Eye == Handedness.Right);
			dominantHandLeftButton.EnableInClassList(selected, Dominance.Hand == Handedness.Left);
			dominantHandRightButton.EnableInClassList(selected, Dominance.Hand == Handedness.Right);
		}

		private void OnLightEffectsChanged(bool enabled)
		{
			lightEffectsToggle.SetValueWithoutNotify(enabled);
		}

		private void OnHealthPassthroughTintChanged(bool enabled)
		{
			healthPassthroughTintToggle.SetValueWithoutNotify(enabled);
		}

		// a debugging tool: the status reports the folder path verbatim, unlocalized
		// private async void CaptureAlignmentDiagnosis()
		// {
		// 	if (AlignmentDiagnosis.InProgress) return;
		// 	captureAlignmentDiagnosisButton.SetEnabled(false);
		// 	alignmentDiagnosisStatus.text = "Capturing…";
		// 	try
		// 	{
		// 		string folder = await AlignmentDiagnosis.CaptureAsync();
		// 		if (alignmentDiagnosisStatus != null) alignmentDiagnosisStatus.text = $"Saved to {folder}";
		// 	}
		// 	catch (Exception e)
		// 	{
		// 		Debug.LogException(e, this);
		// 		if (alignmentDiagnosisStatus != null) alignmentDiagnosisStatus.text = $"Capture failed: {e.Message}";
		// 	}
		// 	finally
		// 	{
		// 		captureAlignmentDiagnosisButton?.SetEnabled(true);
		// 	}
		// }

		private void UnprovisionHeadset()
		{
			HeadsetConfiguration.Instance?.Unprovision();
		}

		private void RefreshHeadsetConfiguration()
		{
			bool pinned = HeadsetConfiguration.PinnedHostEnabled;
			bool locked = HeadsetConfiguration.MenuPasswordRequired;
			bool provisioned = HeadsetConfiguration.IsProvisioned;
			provisioningStatus.text = pinned
				? MenuCopy.Format("SettingsMenu", locked ? "provisioning.host-locked" : "provisioning.host", HeadsetConfiguration.PinnedHostAddress)
				: MenuCopy.Get("SettingsMenu", locked ? "provisioning.locked" : "provisioning.none");
			unprovisionButton.style.display = provisioned ? DisplayStyle.Flex : DisplayStyle.None;
			DisplayStyle access = provisioned ? DisplayStyle.Flex : DisplayStyle.None;
			provisioningSidebarButton.style.display = access;
			provisioningListButton.style.display = access;
			if (!provisioned && navView.CurrentPage?.name == "operator-provisioning-page")
				navView.GoToRootPage(navView.GetPage(navView.FirstPageName));
		}
	}
}
