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
		private const int ManualJoinGracePeriodMs = 2000;
		private static NetworkManager Manager => NetworkManager.Singleton;

		[SerializeField] private IntObject hostModeSetting;
		[SerializeField] private OperatorQRScanner scannerPrefab;

		private NavView navView;
		private NavPage homePage;
		private NavPage joinPage;
		private bool? networkWarningShown;
		private bool? wifiWarningShown;
		private MenuAlerts alerts;
		private Alert disconnectConfirmation;
		private Alert networkAlert;
		private Alert wifiOffAlert;
		private Alert bluetoothOffAlert;
		private MainMenuController mainMenu;
		private SessionDiscoveryController sessionDiscoveryController;

		private HostModePicker hostModePicker;
		private MenuWordTransition words;
		private bool directHostingSupported;
		private FlashingLabel sessionDiscoveryStatus;
		private Label joinStatus;
		private Throbber joinThrobber;
		private string shownDiscoveryKey;
		private bool discoveryPaused;
		private IVisualElementScheduledItem resumeDiscoveryOnJoin;

		private string manualIp;
		private string manualRoom = "";

		private Throbber sessionThrobber;
		private Label sessionAddress;
		private readonly List<Label> connectAddresses = new();
		private readonly List<Button> leaveButtons = new();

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
			words = new MenuWordTransition(Require<Label>(root, "transition-word"));
			navView.CreatePageTransition = (previous, next) => mainMenu.OnScreen ? null : words.Begin(previous, next, mainMenu.WorldTitles);
			homePage = navView.GetPage("home-page");
			joinPage = navView.GetPage("join-page");
			joinStatus = Require<Label>(joinPage, "join-status");
			joinThrobber = Require<Throbber>(joinPage, "join-throbber");
			sessionThrobber = Require<Throbber>(root, "session-throbber");
			sessionAddress = Require<Label>(root, "session-address");
			bindings.Click(Require<Button>(root, "disconnect-button"), Disconnect);
			root.Query<Label>("connect-address").ForEach(connectAddresses.Add);
			root.Query<Button>("leave-session-button").ForEach(leaveButtons.Add);
			foreach (Button button in leaveButtons)
				bindings.Click(button, () => alerts.Show(disconnectConfirmation));
			networkWarningShown = null;
			wifiWarningShown = null;
			sessionDiscoveryStatus = Require<FlashingLabel>(root, "session-discovery-status");
			shownDiscoveryKey = null;

			Require<NavButton>(root, "host-settings-button").clickable = new PressClickable(OpenHostSettings);

			hostModePicker = new HostModePicker(root, bindings, hostModeSetting,
				directHostingSupported, Host, alerts.Show);

			manualIp ??= NetcodeManagement.GetLocalIPv4();
			BindJoin(root, "ip-field", "connect-button", manualIp, value => manualIp = value, NetcodeManagement.ConnectLAN);
			BindJoin(root, "room-field", "connect-relay-button", manualRoom, value => manualRoom = value, NetcodeManagement.ConnectUnityServices);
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
			mainMenu.SessionVisibilityChanged += OnSessionVisibilityChanged;

			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			OperatorQRScanner.ScanningChanged += OnOperatorQRScanningChanged;
			OperatorQRScanner.ScannerUnavailable += HandleScannerUnavailable;
			LeaveSessionWhenAsleep.LongSleepEnded += HandleLongSleep;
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
			ClearDisconnectConfirmation();
			alerts.Unbind();
			MenuCopy.Changed -= OnCopyChanged;
			if (sessionDiscoveryStatus != null)
				sessionDiscoveryStatus.Flashing = false;
			joinThrobber.Running = false;

			sessionThrobber.Running = false;
			sessionAddress = null;
			connectAddresses.Clear();
			leaveButtons.Clear();
			connectivity.Stop();
			connectivity.WifiEnabledChanged -= OnWifiEnabledChanged;
			connectivity.LanConnectionChanged -= OnLanConnectionChanged;
			connectivity.InternetConnectionChanged -= OnInternetConnectionChanged;
			connectivity.BluetoothEnabledChanged -= OnBluetoothEnabledChanged;
			hostModePicker = null;
			bindings.Dispose();

			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			OperatorQRScanner.ScanningChanged -= OnOperatorQRScanningChanged;
			OperatorQRScanner.ScannerUnavailable -= HandleScannerUnavailable;
			LeaveSessionWhenAsleep.LongSleepEnded -= HandleLongSleep;
			if (mainMenu != null) mainMenu.SessionVisibilityChanged -= OnSessionVisibilityChanged;
			sessionDiscoveryController?.SetMenuAllowsListening(true);

			if (navView != null)
			{
				navView.CreatePageTransition = null;
				navView.Changed -= OnNavPageChange;
				navView = null;
			}
			CancelDiscoveryResume();
		}

		private void OnCopyChanged()
		{
			shownDiscoveryKey = null;
			OnNetcodeStateChanged(NetcodeManagement.State);
			RefreshHostModes();
		}

		private void Update()
		{
			if (!mainMenu.SessionVisible ||
				(navView.CurrentPage != homePage && navView.CurrentPage != joinPage))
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
			MenuCopy.SetBinding(sessionDiscoveryStatus, "text", "ConnectionMenu", key);
			bool warning = key == unjoinableKey || key == "discovery.bluetooth-off";
			sessionDiscoveryStatus.parent.EnableInClassList("warning", warning);
			MenuCopy.SetBinding(joinStatus, "text", "ConnectionMenu", key);
			joinStatus.EnableInClassList("warning", warning);
			joinThrobber.style.display = warning ? DisplayStyle.None : DisplayStyle.Flex;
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

		private void RefreshHostModes()
		{
			bool bluetoothOn = !connectivity.HasBluetoothState || connectivity.BluetoothIsEnabled;
			hostModePicker?.Refresh(connectivity.WifiIsEnabled, connectivity.HasLocalNetwork,
				connectivity.HasFullInternet, bluetoothOn);
		}

		private void ConnectToOperator()
		{
			if (mainMenu == null)
				mainMenu = FindAnyObjectByType<MainMenuController>();

			OperatorQRScanner.StartScanning(scannerPrefab);
			if (OperatorQRScanner.IsScanning) mainMenu?.SetVisible(false);
		}

		private void HandleLongSleep()
		{
			OperatorQRScanner.StopScanning();
			if (discoveryPaused) ResumeDiscovery();
		}

		private void HandleScannerUnavailable()
		{
			alerts.Show(MenuAlerts.LocalizedError("ConnectionMenu", "error.scan-title", "error.scan-details"));
			mainMenu.SetVisible(true);
		}

		private void OnOperatorQRScanningChanged(bool _) => RefreshSessionConnectionState();

		private void OnNavPageChange(NavPage page)
		{
			if (mainMenu.OnCompanionScreen && page?.name != "manual-connect-page")
				OperatorQRScanner.StopScanning();
			RefreshSessionConnectionState();
		}

		private void OnSessionVisibilityChanged(bool visible)
		{
			if (!visible)
			{
				discoveryPaused = false;
				alerts.Hide(disconnectConfirmation);
			}
			if (visible && OperatorQRScanner.IsScanning)
				OperatorQRScanner.StopScanning();

			RefreshSessionConnectionState();
		}

		private bool AutomaticDiscoveryAllowed()
		{
			if (discoveryPaused)
				return false;

			return !mainMenu.SessionVisible || mainMenu.SettingsSelected ||
				navView.CurrentPage == homePage || navView.CurrentPage == joinPage;
		}

		private void RefreshSessionConnectionState()
		{
			sessionDiscoveryController?.SetMenuAllowsListening(AutomaticDiscoveryAllowed());
			if (sessionDiscoveryStatus == null) return;
			sessionDiscoveryStatus.parent.EnableInClassList("discovery-paused", discoveryPaused);
			bool showDiscovery = mainMenu.SessionVisible && !OperatorQRScanner.IsScanning;
			bool showingJoin = showDiscovery && navView.CurrentPage == joinPage;
			if (discoveryPaused && showingJoin)
				resumeDiscoveryOnJoin ??= joinPage.schedule.Execute(ResumeDiscovery).StartingIn(ManualJoinGracePeriodMs);
			else
				CancelDiscoveryResume();

			sessionDiscoveryStatus.Flashing = showDiscovery && !discoveryPaused && navView.CurrentPage == homePage;
			joinThrobber.Running = showingJoin;
			sessionThrobber.Running = mainMenu.SessionVisible && navView.CurrentPage?.name == "session-page";
		}

		private void OnNetcodeStateChanged(NetcodeState state)
		{
			if (state != NetcodeState.Connected) ClearDisconnectConfirmation();
			if (state != NetcodeState.Disconnected && discoveryPaused)
				ResumeDiscovery();
			else
				RefreshSessionConnectionState();
			words.Hosting = NetcodeManagement.IsHosting;
			string address = "";
			bool relay = false;
			if (state != NetcodeState.Disconnected)
			{
				NetworkTransport transport = Manager?.NetworkConfig?.NetworkTransport;
				relay = transport?.GetType().Name == "DistributedAuthorityTransport";
				if (relay) address = NetcodeManagement.CurrentSessionName;
				else if (transport is UnityTransport unityTransport &&
					(Manager.IsListening || string.IsNullOrEmpty(NetcodeManagement.DirectSessionToken)))
					address = unityTransport.ConnectionData.Address;
			}

			if (state == NetcodeState.Connecting)
			{
				sessionAddress.style.display = string.IsNullOrEmpty(address) ? DisplayStyle.None : DisplayStyle.Flex;
				sessionAddress.text = relay ? MenuCopy.Format("ConnectionMenu", "session.relay", address) : address;
			}
			foreach (Label label in connectAddresses) label.text = address;
			if (state == NetcodeState.Connected)
				disconnectConfirmation ??= ConfigureLeaveSession(leaveButtons, NetcodeManagement.IsHosting, Disconnect);
		}

		private static bool CanConnect => NetcodeManagement.State == NetcodeState.Disconnected &&
			!NetcodeManagement.IsHosting && Manager != null && !Manager.IsListening && !Manager.ShutdownInProgress;

		private void Host(NetcodeManagement.Protocol mode)
		{
			if (!CanConnect) return;
			words.ConnectionButton = HostModePicker.ButtonName(mode);
			NetcodeManagement.Host(mode);
		}

		private void BindJoin(VisualElement root, string fieldName, string buttonName, string value,
			Action<string> remember, Action<string> connect)
		{
			TextField field = Require<TextField>(root, fieldName);
			Button submit = Require<Button>(root, buttonName);
			field.SetValueWithoutNotify(value);
			submit.SetEnabled(!string.IsNullOrWhiteSpace(value));
			bindings.Value(field, change =>
			{
				remember(change.newValue);
				submit.SetEnabled(!string.IsNullOrWhiteSpace(change.newValue));
			});
			bindings.Click(submit, () =>
			{
				if (!CanConnect || string.IsNullOrWhiteSpace(field.value)) return;
				words.ConnectionButton = buttonName;
				connect(field.value.Trim());
			});
		}

		private void OpenHostSettings()
		{
			if (CameraLessHeadset.IsThisDevice)
				alerts.Show(MenuAlerts.LocalizedError("ConnectionMenu", "host-mode.blocked.no-camera",
					"host-mode.blocked.no-camera.details"));
			else
				navView.GoToPage("host-settings-page");
		}

		private void OnWifiEnabledChanged(bool isEnabled)
		{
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
			bool wifiOff = !connectivity.WifiIsEnabled && !connectivity.HasLocalNetwork;
			if (wifiWarningShown != wifiOff)
			{
				wifiWarningShown = wifiOff;
				alerts.SetShown(wifiOffAlert, wifiOff);
			}

			bool missesWhatItNeeds = CameraLessHeadset.IsThisDevice
				? !connectivity.HasFullInternet
				: !connectivity.HasLocalNetwork && !directHostingSupported;
			bool show = missesWhatItNeeds && !wifiOff;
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

		private static Alert ConnectivityAlert(string page, string bodyKey, string openSettingsKey, Action openSettings)
		{
			string titleKey = page + ".navheader-2.title";
			if (Application.platform == RuntimePlatform.IPhonePlayer && page != "ConnectionBluetoothErrorPage")
			{
				titleKey = "error.ios-wifi-title";
				bodyKey = "error.ios-wifi-details";
			}
			Alert alert = MenuAlerts.Error(MenuCopy.String("ConnectionMenu", titleKey),
				MenuCopy.String("ConnectionMenu", bodyKey));
			if (Application.platform != RuntimePlatform.Android) return alert;
			alert.SecondaryText = alert.PrimaryText;
			alert.PrimaryText = MenuCopy.String("ConnectionMenu", openSettingsKey);
			alert.Primary = openSettings;
			return alert;
		}

		public static Alert ConfigureLeaveSession(IEnumerable<Button> buttons, bool hosting, Action disconnect)
		{
			string leaveKey = hosting ? "session.stop-hosting" : "ConnectionSessionPage.disconnect-button.text";
			foreach (Button button in buttons)
				MenuCopy.SetBinding(button, "text", "ConnectionMenu", leaveKey);

			return new Alert
			{
				Title = MenuCopy.String("ConnectionMenu", hosting ? "session.confirm-stop-hosting" : "session.confirm-disconnect"),
				PrimaryText = MenuCopy.String("ConnectionMenu", leaveKey),
				PrimaryIsDestructive = true,
				Primary = disconnect,
				SecondaryText = MenuCopy.String("ConnectionMenu", "session.cancel"),
				UserDismissible = true
			};
		}

		private void ClearDisconnectConfirmation()
		{
			alerts.Hide(disconnectConfirmation);
			disconnectConfirmation = null;
		}

		private void Disconnect()
		{
			// A host still advertising after we leave would otherwise bring us straight back.
			discoveryPaused = NetcodeManagement.State == NetcodeState.Connected && !NetcodeManagement.IsHosting;
			if (discoveryPaused && HeadsetConfiguration.PinnedHostEnabled) sessionDiscoveryController.SetRecoveryMenuOpen(true);
			RefreshSessionConnectionState();
			NetcodeManagement.Disconnect();
		}

		private void CancelDiscoveryResume()
		{
			resumeDiscoveryOnJoin?.Pause();
			resumeDiscoveryOnJoin = null;
		}

		private void ResumeDiscovery()
		{
			discoveryPaused = false;
			if (HeadsetConfiguration.PinnedHostEnabled) sessionDiscoveryController.SetRecoveryMenuOpen(false);
			RefreshSessionConnectionState();
		}
	}
}
