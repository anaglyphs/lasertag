using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Operator;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using Anaglyph.VariableObjects;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	[DefaultExecutionOrder(100)]
	public class ConnectionMenu : MonoBehaviour
	{
		private enum SessionState
		{
			Connecting,
			Colocating,
			Connected
		}

		private static NetworkManager Manager => NetworkManager.Singleton;

		[SerializeField] private IntObject hostModeSetting;

		private NavView navView;
		private NavPage homePage;
		private NavPage matchPage;
		private NavButton disconnectButton;
		private bool? networkWarningShown;
		private MenuAlerts alerts;
		private Alert networkAlert;
		private Alert wifiOffAlert;
		private Alert bluetoothOffAlert;
		private UIToolkitPanelXRSetup panel;
		private MainMenuController mainMenu;
		private SessionDiscoveryController sessionDiscoveryController;

		private HostModePicker hostModePicker;
		private bool directHostingSupported;
		private FlashingLabel sessionDiscoveryStatus;
		private string shownDiscoveryKey;
		private Button resumeDiscovery;
		private bool discoveryPaused;

		private Toggle useRelayToggle;
		private VisualElement ipFieldRow;
		private TextField ipField;
		private VisualElement roomFieldRow;
		private TextField roomField;
		private bool useRelay;
		private string manualIp;
		private string manualRoom = "";

		private readonly List<Label> sessionStates = new();
		private readonly List<Label> sessionAddresses = new();

		private readonly ConnectionConnectivityMonitor connectivity = new();
		private readonly UIEventBindings bindings = new();

		private void InitializeUI()
		{
			bindings.Dispose();
			UIDocument document = GetComponent<UIDocument>();
			VisualElement root = document?.rootVisualElement;
			if (root == null)
				throw new InvalidOperationException(
					"ConnectionMenu requires an enabled UIDocument with a visual tree.");

			root = Require<VisualElement>(root, "connection-view");
			root.MakeButtonsActOnPress();
			navView = Require<NavView>(root, "session-nav");
			homePage = navView.GetPage("home-page");
			matchPage = navView.GetPage("match-session-page");
			matchPage.NavigatingBack += HandleMatchBack;
			NavHeader header = Require<NavHeader>(matchPage, "match-header");
			disconnectButton = header.Q<NavButton>();
			disconnectButton.AddToClassList("destructive");
			RefreshDisconnectLabel();
			root.Query<Label>("session-state").ForEach(sessionStates.Add);
			root.Query<Label>("session-address").ForEach(sessionAddresses.Add);
			bindings.Click(Require<Button>(root, "disconnect-button"), Disconnect);
			networkWarningShown = null;
			sessionDiscoveryStatus = Require<FlashingLabel>(root, "session-discovery-status");
			resumeDiscovery = Require<Button>(root, "resume-discovery-button");
			bindings.Click(resumeDiscovery, ResumeDiscovery);
			shownDiscoveryKey = null;

			bindings.Click(Require<Button>(root, "host-button"), Host);
			Require<NavButton>(root, "host-settings-button").clickable = new PressClickable(OpenHostSettings);

			hostModePicker = new HostModePicker(root, bindings, hostModeSetting,
				directHostingSupported || Application.isEditor, alerts.Show);

			useRelayToggle = Require<Toggle>(root, "use-relay-toggle");
			ipFieldRow = Require<VisualElement>(root, "ip-field-row");
			ipField = Require<TextField>(root, "ip-field");
			roomFieldRow = Require<VisualElement>(root, "room-field-row");
			roomField = Require<TextField>(root, "room-field");
			bindings.Value(useRelayToggle, change =>
			{
				useRelay = change.newValue;
				UpdateManualConnectionFields(useRelay);
			});
			bindings.Value(ipField, change => manualIp = change.newValue);
			bindings.Value(roomField, change => manualRoom = change.newValue);

			manualIp ??= NetcodeManagement.GetLocalIPv4();
			useRelayToggle.SetValueWithoutNotify(useRelay);
			ipField.SetValueWithoutNotify(manualIp);
			roomField.SetValueWithoutNotify(manualRoom);
			UpdateManualConnectionFields(useRelay);

			bindings.Click(Require<Button>(root, "connect-button"), Connect);
			bindings.Click(Require<Button>(root, "connect-operator-button"), ConnectToOperator);

			navView.Changed += OnNavPageChange;
		}

		// Subscribed for the component's whole lifetime, not just while enabled —
		// an error raised while this panel is hidden still has to reach the user.
		private void Awake()
		{
			alerts = new MenuAlerts(MenuErrorArea.Connection);
			networkAlert = ConnectivityAlert("ConnectionNetworkErrorPage", CameraLessHeadset.IsThisDevice
					? "ConnectionNetworkErrorPage.internet-needed.text" : "ConnectionNetworkErrorPage.label-3.text",
				"ConnectionNetworkErrorPage.open-wifi-settings-button.text", ConnectionConnectivityMonitor.OpenWifiSettings);
			wifiOffAlert = ConnectivityAlert("ConnectionWifiOffPage", "ConnectionWifiOffPage.label-3.text",
				"ConnectionNetworkErrorPage.open-wifi-settings-button.text", ConnectionConnectivityMonitor.OpenWifiSettings);
			bluetoothOffAlert = ConnectivityAlert("ConnectionBluetoothErrorPage", "ConnectionBluetoothErrorPage.label-3.text",
				"ConnectionBluetoothErrorPage.open-bluetooth-settings-button.text", ConnectionConnectivityMonitor.OpenBluetoothSettings);
			directHostingSupported = NetcodeManagement.DirectHostingSupported;
			ColocationManager.AuthorityAnchorSharingChanged += OnHostAnchorSharingChanged;
			sessionDiscoveryController =
				GetComponentInParent<SessionDiscoveryController>();
			mainMenu = GetComponentInParent<MainMenuController>();
			if (sessionDiscoveryController == null)
				throw new InvalidOperationException(
					"ConnectionMenu requires SessionConnectionController in its parent hierarchy.");
		}

		private void OnDestroy()
		{
			ColocationManager.AuthorityAnchorSharingChanged -= OnHostAnchorSharingChanged;
			sessionDiscoveryController?.SetMenuAllowsListening(true);
			alerts?.Dispose();
			connectivity.Dispose();
		}

		private void OnEnable()
		{
			InitializeUI();
			MenuCopy.Changed += OnCopyChanged;
			panel = GetComponent<UIToolkitPanelXRSetup>();
			if (panel == null)
				throw new InvalidOperationException(
					"ConnectionMenu requires UIToolkitPanelXRSetup on the same object.");

			mainMenu.TabChanged += RefreshSessionConnectionState;
			panel.VisibleChanged += OnPanelVisibilityChanged;

			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			OperatorQRScanner.ScanningChanged += OnOperatorQRScanningChanged;
			ColocationManager.LocalizedChanged += OnLocalizedChanged;
			hostModeSetting.Changed += OnHostModeSettingChanged;
			RefreshSessionConnectionState();

			RefreshHostModes();
			OnNetcodeStateChanged(NetcodeManagement.State);
			connectivity.WifiEnabledChanged += OnWifiEnabledChanged;
			connectivity.LanConnectionChanged += OnLanConnectionChanged;
			connectivity.InternetConnectionChanged += OnInternetConnectionChanged;
			connectivity.BluetoothEnabledChanged += OnBluetoothEnabledChanged;
			connectivity.Start();

			alerts.Bind(navView);
		}

		private void OnDisable()
		{
			alerts.Unbind();
			MenuCopy.Changed -= OnCopyChanged;
			if (sessionDiscoveryStatus != null)
				sessionDiscoveryStatus.Flashing = false;

			mainMenu.TabChanged -= RefreshSessionConnectionState;
			matchPage.NavigatingBack -= HandleMatchBack;
			sessionStates.Clear();
			sessionAddresses.Clear();
			connectivity.Stop();
			connectivity.WifiEnabledChanged -= OnWifiEnabledChanged;
			connectivity.LanConnectionChanged -= OnLanConnectionChanged;
			connectivity.InternetConnectionChanged -= OnInternetConnectionChanged;
			connectivity.BluetoothEnabledChanged -= OnBluetoothEnabledChanged;
			bindings.Dispose();

			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			OperatorQRScanner.ScanningChanged -= OnOperatorQRScanningChanged;
			ColocationManager.LocalizedChanged -= OnLocalizedChanged;
			hostModeSetting.Changed -= OnHostModeSettingChanged;
			if (panel != null)
				panel.VisibleChanged -= OnPanelVisibilityChanged;
			sessionDiscoveryController?.SetMenuAllowsListening(true);

			if (navView != null)
			{
				navView.Changed -= OnNavPageChange;
				navView = null;
			}
		}

		private void RefreshDisconnectLabel() =>
			disconnectButton.text = MenuCopy.Get("ConnectionMenu", "ConnectionSessionPage.disconnect-button.text");

		private void OnCopyChanged()
		{
			RefreshDisconnectLabel();
			shownDiscoveryKey = null;
			OnNetcodeStateChanged(NetcodeManagement.State);
			RefreshHostModes();
		}

		private void Update()
		{
			if (sessionDiscoveryStatus == null || discoveryPaused || mainMenu.SettingsSelected || mainMenu.MatchSelected)
				return;

			string unjoinableKey = UnjoinableSessionKey(SessionDiscovery.UnjoinableSessionNearby);
			string key = connectivity.HasBluetoothState && !connectivity.BluetoothIsEnabled
				? "discovery.bluetooth-off"
				: unjoinableKey != null
					? unjoinableKey
					: sessionDiscoveryController != null && sessionDiscoveryController.IsListening
						? "discovery.searching"
						: "discovery.preparing";
			if (key == shownDiscoveryKey) return;
			shownDiscoveryKey = key;
			sessionDiscoveryStatus.text = MenuCopy.Get("ConnectionMenu", key);
			sessionDiscoveryStatus.EnableInClassList("warning", key == unjoinableKey);
		}

		private static string UnjoinableSessionKey(UnjoinableSessionReason reason) => reason switch
		{
			UnjoinableSessionReason.WifiOff => "discovery.unjoinable.wifi-off",
			UnjoinableSessionReason.NoLocalNetwork => "discovery.unjoinable.no-local-network",
			UnjoinableSessionReason.NoInternet => "discovery.unjoinable.no-internet",
			UnjoinableSessionReason.DirectUnsupported => "discovery.unjoinable.direct-unsupported",
			UnjoinableSessionReason.Refused => "discovery.unjoinable.refused",
			_ => null
		};

		private void OnHostModeSettingChanged(int _) => RefreshHostModes();

		private void RefreshHostModes()
		{
			bool bluetoothOn = !connectivity.HasBluetoothState || connectivity.BluetoothIsEnabled;
			hostModePicker?.Refresh(connectivity.WifiIsEnabled, connectivity.HasLocalNetwork,
				connectivity.HasFullInternet, bluetoothOn);
		}

		private void UpdateManualConnectionFields(bool usingRelay)
		{
			ipFieldRow.style.display = usingRelay ? DisplayStyle.None : DisplayStyle.Flex;
			roomFieldRow.style.display = usingRelay ? DisplayStyle.Flex : DisplayStyle.None;
		}

		private void Connect()
		{
			if (useRelayToggle.value)
				NetcodeManagement.ConnectUnityServices(roomField.value);
			else
				NetcodeManagement.ConnectLAN(ipField.value);
		}

		private void ConnectToOperator()
		{
			if (mainMenu == null)
				mainMenu = FindAnyObjectByType<MainMenuController>();

			OperatorQRScanner.StartScanning();
			mainMenu?.SetVisible(false);
		}

		private void OnOperatorQRScanningChanged(bool _) => RefreshSessionConnectionState();

		private void OnNavPageChange(NavPage page) => RefreshSessionConnectionState();

		private void OnPanelVisibilityChanged(bool visible)
		{
			if (!visible) discoveryPaused = false;
			if (visible && OperatorQRScanner.IsScanning)
				OperatorQRScanner.StopScanning();

			RefreshSessionConnectionState();
		}

		private bool AutomaticDiscoveryAllowed()
		{
			if (discoveryPaused || OperatorQRScanner.IsScanning)
				return false;

			return !panel.IsVisible || mainMenu.SettingsSelected || navView.CurrentPage == homePage;
		}

		private void RefreshSessionConnectionState()
		{
			sessionDiscoveryController?.SetMenuAllowsListening(AutomaticDiscoveryAllowed());
			if (sessionDiscoveryStatus == null) return;
			sessionDiscoveryStatus.style.display = discoveryPaused ? DisplayStyle.None : DisplayStyle.Flex;
			resumeDiscovery.style.display = discoveryPaused ? DisplayStyle.Flex : DisplayStyle.None;
			sessionDiscoveryStatus.Flashing = !discoveryPaused && panel.IsVisible && !mainMenu.SettingsSelected &&
				!mainMenu.MatchSelected && navView.CurrentPage == homePage;
		}

		private void OnNetcodeStateChanged(NetcodeState state)
		{
			if (state != NetcodeState.Disconnected) discoveryPaused = false;
			RefreshSessionConnectionState();
			if (state == NetcodeState.Disconnected) return;
			string address = SessionAddress();
			foreach (Label label in sessionAddresses) label.text = address;
			if (state == NetcodeState.Connecting) SetSessionState(SessionState.Connecting);
			else OnLocalizedChanged(ColocationManager.IsLocalized);
		}

		private static string SessionAddress()
		{
			NetworkTransport transport = Manager?.NetworkConfig?.NetworkTransport;
			if (transport == null) return "";
			if (transport.GetType().Name == "DistributedAuthorityTransport")
				return MenuCopy.Format("ConnectionMenu", "session.relay", NetcodeManagement.CurrentSessionName);
			if (transport is UnityTransport unityTransport && Manager.IsListening)
				return unityTransport.ConnectionData.Address;
			return "";
		}

		private void OnLocalizedChanged(bool isLocalized)
		{
			if (NetcodeManagement.State == NetcodeState.Connected)
				SetSessionState(isLocalized ? SessionState.Connected : SessionState.Colocating);
		}

		private void SetSessionState(SessionState state)
		{
			string key = state switch
			{
				SessionState.Connecting => "session.connecting",
				SessionState.Colocating => "session.aligning",
				_ => Manager != null && Manager.CurrentSessionOwner == Manager.LocalClientId
					? "session.hosting" : "session.connected"
			};
			string text = MenuCopy.Get("ConnectionMenu", key);
			foreach (Label label in sessionStates) label.text = text;
		}

		private void OpenHostSettings()
		{
			if (CameraLessHeadset.IsThisDevice)
				alerts.Show(MenuAlerts.LocalizedError("ConnectionMenu", "host-mode.blocked.no-camera",
					"host-mode.blocked.no-camera.details"));
			else
				navView.GoToPage("host-settings-page");
		}

		private void Host()
		{
			if (hostModePicker.SelectedMode is { } mode)
				NetcodeManagement.Host(mode);
		}

		private void OnWifiEnabledChanged(bool isEnabled)
		{
			alerts.SetShown(wifiOffAlert, !isEnabled);
			RefreshNetworkWarning();
			RefreshHostModes();
		}

		private void OnLanConnectionChanged(bool isConnected)
		{
			RefreshNetworkWarning();
			RefreshSessionConnectionState();
			RefreshHostModes();
		}

		private void OnInternetConnectionChanged()
		{
			RefreshNetworkWarning();
			RefreshHostModes();
		}

		// A headset without a camera aligns only through the internet, however it connects. For the
		// rest, the mode cards explain a missing network where there is direct hosting. Wi-Fi off has its own modal
		private void RefreshNetworkWarning()
		{
			bool missesWhatItNeeds = CameraLessHeadset.IsThisDevice
				? !connectivity.HasFullInternet
				: !connectivity.HasLocalNetwork && !directHostingSupported;
			bool show = missesWhatItNeeds && connectivity.WifiIsEnabled;
			// only on a change, so a dismissed warning stays dismissed
			if (show == networkWarningShown) return;
			networkWarningShown = show;
			alerts.SetShown(networkAlert, show);
		}

		private void OnHostAnchorSharingChanged()
		{
			if (!CameraLessHeadset.IsThisDevice) return;
			if (ColocationManager.AuthoritySharesNoAnchors)
			{
				SessionDiscovery.RefuseSessionJoinedLast();
				NetcodeManagement.Disconnect();
				alerts.Show(MenuAlerts.LocalizedError("ConnectionMenu", "error.host-not-quest-title", "error.host-not-quest-details"));
				return;
			}

			if (!ColocationManager.AuthorityIsOffline) return;
			alerts.Show(MenuAlerts.LocalizedError("ConnectionMenu", "error.host-offline-title", "error.host-offline-details"));
		}

		private void OnBluetoothEnabledChanged(bool isEnabled)
		{
			alerts.SetShown(bluetoothOffAlert, !isEnabled);
			RefreshHostModes();
		}

		private static Alert ConnectivityAlert(string page, string bodyKey, string openSettingsKey, Action openSettings) => new()
		{
			Title = MenuCopy.String("ConnectionMenu", page + ".navheader-2.title"),
			Body = MenuCopy.String("ConnectionMenu", bodyKey),
			PrimaryText = MenuCopy.String("ConnectionMenu", openSettingsKey),
			Primary = openSettings,
			SecondaryText = MenuCopy.String("ConnectionMenu", "ConnectionErrorPage.dismiss-error-button.text"),
			IsError = true
		};

		private void HandleMatchBack()
		{
			if (NetcodeManagement.State == NetcodeState.Connected) Disconnect();
		}

		private void Disconnect()
		{
			// A host still advertising after we leave would otherwise bring us straight back.
			discoveryPaused = NetcodeManagement.State == NetcodeState.Connected && !NetcodeManagement.IsHosting;
			if (discoveryPaused && HeadsetConfiguration.PinnedHostEnabled) sessionDiscoveryController.SetRecoveryMenuOpen(true);
			RefreshSessionConnectionState();
			NetcodeManagement.Disconnect();
		}

		private void ResumeDiscovery()
		{
			discoveryPaused = false;
			if (HeadsetConfiguration.PinnedHostEnabled) sessionDiscoveryController.SetRecoveryMenuOpen(false);
			RefreshSessionConnectionState();
		}
	}
}
