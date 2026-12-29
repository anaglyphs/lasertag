using System;
using System.Threading;
using System.Collections.Generic;
using Anaglyph.LaserTag.Interface;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Operator.Freecam;
using Anaglyph.LaserTag.Player;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using Anaglyph.Updates;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR.SharedSpaces;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Localization;
using UnityEngine.UIElements;
using UnityEngine.XR;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Operator
{
	/// <summary>
	/// The desktop server panel. The operator does not play: this machine hosts over
	/// LAN with the map's supported alignment method as soon as the game starts, and the panel is there
	/// to run maps and matches for the headsets that join.
	/// </summary>
	[DefaultExecutionOrder(100)]
	[RequireComponent(typeof(UIDocument))]
	[RequireComponent(typeof(HeadsetConfiguration))]
	public class OperatorMenu : MonoBehaviour
	{
		private const float refreshIntervalSeconds = 1f;
		private static readonly int focusPointPropertyId = Shader.PropertyToID("_FocusPoint");

		[SerializeField] private Material envScanMaterial;
		private Material envScanMaterialInstance;
		private EnvMesher styledEnvMesher;

		private LocalizedString hostError;
		private LocalizedString configurationMessage;
		private Label sessionStateLabel;
		private Label sessionAddressLabel;
		private Button hostButton;
		private Button disconnectButton;
		private Button showQrButton;
		private NavPage hostSettingsPage;

		private VisualElement qrPopupBackdrop;
		private Image qrPopupImage;
		private Label qrPopupAddress;
		private Texture2D qrPopupTexture;
		private string qrPopupPayload;
		private bool qrPopupVisible;
		private int qrPopupShownFrame;

		private NavView matchNav;
		private NavPage playingPage;

		private NavView mapsNav;
		private NavPage mapEditingPage;
		private MapNameBinder mapName;
		private bool mapSettingsPresented;
		private MenuAlerts mapAlerts;

		private MultiColumnListView clientList;
		private readonly List<OperatorHost.ConnectedClient> clients = new();
		private readonly List<ClientRow> displayedClients = new();
		private ulong? followedClientId;
		private HeadsetConfiguration headsetConfiguration;
		private Toggle requireMenuPasswordToggle;
		private TextField menuPasswordField;
		private Toggle pinHeadsetsToHostToggle;
		private VisualElement menuPasswordGroup;
		private Label headsetConfigurationStatus;
		private Button saveHostSettingsButton;
		private const string SavedPasswordMask = "********";

		private readonly UIEventBindings bindings = new();
		private readonly StaticMenuLocalization staticCopy = new();
		private CancellationTokenSource refreshCancellation;
		private MapManagerUI mapManager;
		private MatchSettingsBinder matchSettings;
		private MatchStartWarningsBinder matchStartWarnings;
		private OperatorUpdatePrompt updatePrompt;
		private QuestInstaller questInstaller;


		private VisualElement viewport;
		private Camera viewportCamera;
		private FreeCameraDriver viewportCameraDriver;

		private const string sidebarWidthPref = "OperatorMenu.SidebarWidth";
		private const string networkHeightPref = "OperatorMenu.NetworkHeight";
		private const string clientListHeightPref = "OperatorMenu.ClientListHeight";

		private TwoPaneSplitView rootSplit;
		private TwoPaneSplitView sidebarSplit;
		private TwoPaneSplitView mainSplit;

		private void Awake() => mapAlerts = new MenuAlerts(MenuErrorArea.Game);
		private void OnDestroy() => mapAlerts?.Dispose();

		private void OnEnable()
		{
			UIDocument document = GetComponent<UIDocument>();
			VisualElement root = document?.rootVisualElement;
			if (root == null)
				throw new InvalidOperationException(
					"OperatorMenu requires an enabled UIDocument with a visual tree.");

			// must happen before anything subscribes to Button.clicked
			root.MakeButtonsActOnPress();

			// The panel shows several navigation views at once, so every element is
			// looked up under the one it belongs to rather than across the document.
			NavView networkNav = Require<NavView>(root, "network-nav");
			matchNav = Require<NavView>(root, "match-nav");

			playingPage = matchNav.GetPage("playing-page");

			sessionStateLabel = Require<Label>(networkNav, "session-state");
			sessionAddressLabel = Require<Label>(networkNav, "session-address");
			hostButton = Require<Button>(networkNav, "host-button");
			disconnectButton = Require<Button>(networkNav, "disconnect-button");
			showQrButton = Require<Button>(networkNav, "show-qr-button");
			if (didStart) BindSessionControls(root);

			qrPopupBackdrop = Require<VisualElement>(root, "qr-popup-backdrop");
			qrPopupImage = Require<Image>(qrPopupBackdrop, "qr-popup-image");
			qrPopupAddress = Require<Label>(qrPopupBackdrop, "qr-popup-address");
			qrPopupImage.scaleMode = ScaleMode.ScaleToFit;
			qrPopupBackdrop.RegisterCallback<PointerDownEvent>(OnQrPopupPointerDown, TrickleDown.TrickleDown);
			qrPopupBackdrop.RegisterCallback<KeyDownEvent>(OnQrPopupKeyDown, TrickleDown.TrickleDown);
			SetDisplayed(qrPopupBackdrop, false);
			qrPopupVisible = false;

			VisualElement clientPanel = Require<VisualElement>(root, "client-list-panel");
			clientList = Require<MultiColumnListView>(clientPanel, "client-list");
			ConfigureClientList();

			headsetConfiguration = GetComponent<HeadsetConfiguration>();
			hostSettingsPage = networkNav.GetPage("host-settings-page");
			requireMenuPasswordToggle =
				Require<Toggle>(hostSettingsPage, "require-menu-password-toggle");
			menuPasswordGroup = Require<VisualElement>(hostSettingsPage, "menu-password-group");
			menuPasswordField = Require<TextField>(hostSettingsPage, "menu-password-field");
			menuPasswordField.isPasswordField = true;
			menuPasswordField.textEdition.hidePlaceholderOnFocus = true;
			pinHeadsetsToHostToggle =
				Require<Toggle>(hostSettingsPage, "pin-headsets-to-host-toggle");
			headsetConfigurationStatus =
				Require<Label>(hostSettingsPage, "headset-configuration-status");
			saveHostSettingsButton =
				Require<Button>(hostSettingsPage, "save-host-settings-button");
			bindings.Value(requireMenuPasswordToggle, _ => OnHostSettingsEdited());
			bindings.Value(pinHeadsetsToHostToggle, _ => OnHostSettingsEdited());
			bindings.Value(menuPasswordField, _ => OnHostSettingsEdited());
			bindings.Click(saveHostSettingsButton, SaveHostSettings);
			hostSettingsPage.NavigatingAway += RefreshHeadsetConfigurationControls;
			RefreshHeadsetConfigurationControls();

			matchSettings = new MatchSettingsBinder(matchNav);
			if (didStart) matchSettings.BindToSpace();
			// map setup happens in the room, on a headset
			matchSettings.SetupMapButton.style.display = DisplayStyle.None;
			matchStartWarnings = new MatchStartWarningsBinder(matchNav);
			BindMapEditing(root);

			BindViewportToCamera(root);
			RestoreSplitSizes(root);

			bindings.Click(hostButton, StartHosting);
			bindings.Click(disconnectButton, NetcodeManagement.Disconnect);
			bindings.Click(showQrButton, ShowQrPopup);
			bindings.Click(matchSettings.StartButton, StartMatchUnlessWarned);
			bindings.Click(Require<Button>(matchNav, "stop-button"),
				() => MatchReferee.Instance?.EndMatch());

			MenuCopy.Changed += RefreshLocalizedCopy;
			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			MatchReferee.StateChanged += OnMatchStateChanged;
			HeadsetConfiguration.Changed += RefreshHeadsetConfigurationControls;

			OnNetcodeStateChanged(NetcodeManagement.State);
			OnMatchStateChanged(MatchReferee.State);
			BeginRefreshLoop().RunUntilCancelled();
		}

		private void OnDisable()
		{
			staticCopy.Dispose();
			refreshCancellation?.Cancel();
			refreshCancellation?.Dispose();
			refreshCancellation = null;
			bindings.Dispose();
			if (qrPopupBackdrop != null)
			{
				qrPopupBackdrop.UnregisterCallback<PointerDownEvent>(OnQrPopupPointerDown, TrickleDown.TrickleDown);
				qrPopupBackdrop.UnregisterCallback<KeyDownEvent>(OnQrPopupKeyDown, TrickleDown.TrickleDown);
				SetDisplayed(qrPopupBackdrop, false);
				qrPopupBackdrop = null;
			}
			qrPopupImage = null;
			qrPopupAddress = null;
			qrPopupVisible = false;
			qrPopupPayload = null;
			if (qrPopupTexture != null)
			{
				Destroy(qrPopupTexture);
				qrPopupTexture = null;
			}
			updatePrompt?.Dispose();
			updatePrompt = null;
			questInstaller?.Dispose();
			questInstaller = null;
			mapManager?.Unbind();
			matchSettings?.Dispose();
			matchSettings = null;
			matchStartWarnings?.Dispose();
			matchStartWarnings = null;
			MenuCopy.Changed -= RefreshLocalizedCopy;
			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			MatchReferee.StateChanged -= OnMatchStateChanged;
			MatchReferee.BotSpawnBlockedChanged -= HandleBotSpawnBlocked;
			if (hostSettingsPage != null)
			{
				hostSettingsPage.NavigatingAway -= RefreshHeadsetConfigurationControls;
				hostSettingsPage = null;
			}
			HeadsetConfiguration.Changed -= RefreshHeadsetConfigurationControls;
			if (mapsNav != null) mapsNav.Changed -= OnMapsPageChanged;
			if (clientList != null) clientList.selectionChanged -= OnClientSelectionChanged;
			followedClientId = null;
			mapAlerts?.Unbind();
			mapName?.Dispose();
			mapName = null;
			mapSettingsPresented = false;
			mapsNav = null;
			SaveSplitSizes();
			UnbindViewportFromCamera();
			if (styledEnvMesher != null)
			{
				styledEnvMesher.SetChunkMaterial(null);
				styledEnvMesher.OcclusionCulling = true;
				styledEnvMesher = null;
			}
			if (envScanMaterialInstance != null)
			{
				Destroy(envScanMaterialInstance);
				envScanMaterialInstance = null;
			}
			matchNav = null;
		}

		private void Update()
		{
			if (qrPopupVisible && Time.frameCount != qrPopupShownFrame &&
			    Keyboard.current != null && Keyboard.current.anyKey.wasPressedThisFrame)
				HideQrPopup();

			RefreshMapSettings();
		}

		private void LateUpdate()
		{
			if (envScanMaterial == null)
				return;

			if (envScanMaterialInstance == null)
				envScanMaterialInstance = new Material(envScanMaterial);

			EnvMesher mesher = EnvMesher.Instance;
			if (mesher != null && mesher != styledEnvMesher)
			{
				mesher.SetChunkMaterial(envScanMaterialInstance);
				// the material cuts away surfaces in front of the focus point, showing what culling would hide
				mesher.OcclusionCulling = false;
				styledEnvMesher = mesher;
			}

			if (viewportCameraDriver != null)
				envScanMaterialInstance.SetVector(focusPointPropertyId, viewportCameraDriver.FocusPoint);
		}

		/// <summary>
		/// The operator edits map names and space alignment without an editing mode:
		/// placing objects needs a headset, so the page is reached by navigating to it.
		/// </summary>
		private void BindMapEditing(VisualElement root)
		{
			mapsNav = Require<NavView>(root, "maps-nav");
			mapManager = GetComponent<MapManagerUI>();
			if (mapManager == null)
				throw new InvalidOperationException("OperatorMenu requires MapManagerUI on the same object.");
			mapEditingPage = mapsNav.GetPage("map-editing-page");
			mapManager.Bind(Require<VisualElement>(mapsNav, "map-catalog-section"),
				() => mapsNav.GoToPage(mapEditingPage), mapAlerts);
			mapName = new MapNameBinder(Require<VisualElement>(mapEditingPage, "map-name-section"));

			bindings.Click(Require<Button>(mapEditingPage, "finish-editing-button"), mapsNav.GoBack);

			mapsNav.Changed += OnMapsPageChanged;
			mapAlerts.Bind(mapsNav);
			OnMapsPageChanged(mapsNav.CurrentPage);
		}

		private void OnMapsPageChanged(NavPage page)
		{
			mapSettingsPresented = page == mapEditingPage;
			RefreshMapSettings();
		}

		private void RefreshMapSettings()
		{
			if (mapSettingsPresented) mapName.Refresh();
		}

		private void Start()
		{
			matchSettings.BindToSpace();
			VisualElement root = GetComponent<UIDocument>().rootVisualElement;
			BindSessionControls(root);
			StartSession().RunUntilCancelled();
		}

		private void BindSessionControls(VisualElement root)
		{
			staticCopy.Bind(root);
			BindInstallers(root);
			MatchReferee.BotSpawnBlockedChanged += HandleBotSpawnBlocked;
			HandleBotSpawnBlocked(false, MatchReferee.BotSpawnBlocked);
		}

		private void HandleBotSpawnBlocked(bool previous, bool blocked) =>
			Require<Label>(playingPage, "bot-spawn-warning").style.display = blocked ? DisplayStyle.Flex : DisplayStyle.None;

		private void BindInstallers(VisualElement root)
		{
			string platformName = Application.platform == RuntimePlatform.LinuxPlayer ? "Linux" : "Windows";
			GitHubReleaseUpdater releases = new("anaglyphs/lasertag", "release/", $"Lasertag-Operator-{platformName}-");
			updatePrompt = new OperatorUpdatePrompt(root, releases);
			questInstaller = new QuestInstaller(Require<NavPage>(root, "quest-install-page"), releases);
		}

		private async Awaitable StartSession()
		{
			LocalizedString error = await OperatorHost.StartSessionAsync(destroyCancellationToken);
			ShowHostError(error);
		}

		private void StartHosting()
		{
			OperatorHost.TryStartHosting(out LocalizedString error);
			ShowHostError(error);
		}

		private void ShowHostError(LocalizedString error)
		{
			if (error == null)
				return;

			hostError = error;
			RefreshLocalizedCopy();
			Debug.LogError($"[{nameof(OperatorMenu)}] {error.GetLocalizedString()}");
		}

		private void OnHostSettingsEdited()
		{
			configurationMessage = null;
			RefreshConfigurationMessage();
			headsetConfigurationStatus.RemoveFromClassList("warning");
			RefreshHostSettingsForm();
		}

		private void RefreshHostSettingsForm()
		{
			HeadsetConfiguration.OperatorSettings settings =
				headsetConfiguration.GetOperatorSettings();
			SetDisplayed(menuPasswordGroup, requireMenuPasswordToggle.value);
			menuPasswordField.textEdition.placeholder =
				settings.hasMenuPassword ? SavedPasswordMask : "";
			saveHostSettingsButton.SetEnabled(
				requireMenuPasswordToggle.value != settings.requireMenuPassword ||
				pinHeadsetsToHostToggle.value != settings.pinHeadsetsToHost ||
				NewMenuPassword.Length > 0);
		}

		private string NewMenuPassword =>
			requireMenuPasswordToggle.value ? menuPasswordField.value ?? "" : "";

		private void SaveHostSettings()
		{
			if (headsetConfiguration.TrySetOperatorSettings(
					requireMenuPasswordToggle.value,
					NewMenuPassword,
					pinHeadsetsToHostToggle.value,
					out LocalizedString error))
			{
				configurationMessage = MenuCopy.String("OperatorMenu", OperatorHost.IsHosting ? "configuration.sent" : "configuration.saved");
				RefreshConfigurationMessage();
				headsetConfigurationStatus.RemoveFromClassList("warning");
				return;
			}

			configurationMessage = error;
			RefreshConfigurationMessage();
			headsetConfigurationStatus.AddToClassList("warning");

			if (!headsetConfiguration.GetOperatorSettings().hasMenuPassword &&
			    NewMenuPassword.Length == 0)
				menuPasswordField.Focus();
		}

		/// <summary>Shows the saved settings, discarding unsaved edits.</summary>
		private void RefreshHeadsetConfigurationControls()
		{
			if (headsetConfiguration == null || requireMenuPasswordToggle == null)
				return;

			HeadsetConfiguration.OperatorSettings settings =
				headsetConfiguration.GetOperatorSettings();
			requireMenuPasswordToggle.SetValueWithoutNotify(settings.requireMenuPassword);
			pinHeadsetsToHostToggle.SetValueWithoutNotify(settings.pinHeadsetsToHost);
			menuPasswordField.SetValueWithoutNotify("");
			configurationMessage = null;
			RefreshConfigurationMessage();
			headsetConfigurationStatus.RemoveFromClassList("warning");
			RefreshHostSettingsForm();
		}

		private void OnNetcodeStateChanged(NetcodeState state)
		{
			hostError = null;
			RefreshLocalizedCopy();

			bool hosting = state != NetcodeState.Disconnected;
			SetDisplayed(hostButton, !hosting);
			SetDisplayed(disconnectButton, hosting);

			matchSettings.StartButton.SetEnabled(state == NetcodeState.Connected);
		}

		/// <summary>
		/// Renders the 3D scene inside the "viewport" element by shrinking the camera's
		/// normalized viewport rect to match it, instead of going through a render texture.
		/// </summary>
		private void BindViewportToCamera(VisualElement root)
		{
			viewport = Require<VisualElement>(root, "viewport");
			viewportCamera = Camera.main;
			viewportCameraDriver = viewportCamera != null
				? viewportCamera.GetComponent<FreeCameraDriver>()
				: null;
			if (viewportCameraDriver == null)
				viewportCameraDriver = FindFirstObjectByType<FreeCameraDriver>();
			if (viewportCameraDriver != null)
				viewportCameraDriver.FollowCleared += OnCameraFollowCleared;

			// The viewport is sized by flex, so it lays out again whenever the window
			// or the panel scale changes.
			viewport.RegisterCallback<GeometryChangedEvent>(OnViewportGeometryChanged);
			MatchCameraRectToViewport();
		}

		private void UnbindViewportFromCamera()
		{
			viewport?.UnregisterCallback<GeometryChangedEvent>(OnViewportGeometryChanged);

			if (viewportCameraDriver != null)
			{
				viewportCameraDriver.FollowCleared -= OnCameraFollowCleared;
				viewportCameraDriver.ClearFollow();
				viewportCameraDriver = null;
			}

			if (viewportCamera != null)
				viewportCamera.rect = new Rect(0, 0, 1, 1);

			viewport = null;
			viewportCamera = null;
		}

		private void OnViewportGeometryChanged(GeometryChangedEvent _) =>
			MatchCameraRectToViewport();

		private void MatchCameraRectToViewport()
		{
			if (viewportCamera == null || viewport == null)
				return;

			// Layout is in panel points rather than pixels, so the rect is taken as a
			// fraction of the panel. That stays correct at any scale or resolution.
			Rect panel = viewport.panel?.visualTree.layout ?? default;
			if (panel.width <= 0 || panel.height <= 0)
				return;

			Rect bounds = viewport.worldBound;
			if (bounds.width <= 0 || bounds.height <= 0 || float.IsNaN(bounds.x))
				return;

			// Panel space runs downwards from the top left; camera rects run upwards
			// from the bottom left.
			viewportCamera.rect = new Rect(
				(bounds.x - panel.x) / panel.width,
				1f - (bounds.yMax - panel.y) / panel.height,
				bounds.width / panel.width,
				bounds.height / panel.height);
		}

		/// <summary>
		/// Applies the operator's last split dimensions. The panel has not
		/// laid out yet, so the stored sizes are what the split views start from.
		/// </summary>
		private void RestoreSplitSizes(VisualElement root)
		{
			rootSplit = Require<TwoPaneSplitView>(root, "root-split");
			sidebarSplit = Require<TwoPaneSplitView>(root, "sidebar-split");
			mainSplit = Require<TwoPaneSplitView>(root, "main-split");

			if (PlayerPrefs.HasKey(sidebarWidthPref))
				rootSplit.fixedPaneInitialDimension = PlayerPrefs.GetFloat(sidebarWidthPref);

			if (PlayerPrefs.HasKey(networkHeightPref))
				sidebarSplit.fixedPaneInitialDimension = PlayerPrefs.GetFloat(networkHeightPref);

			if (PlayerPrefs.HasKey(clientListHeightPref))
				mainSplit.fixedPaneInitialDimension = PlayerPrefs.GetFloat(clientListHeightPref);
		}

		private void SaveSplitSizes()
		{
			StoreDimension(sidebarWidthPref, rootSplit?.fixedPane?.resolvedStyle.width ?? 0);
			StoreDimension(networkHeightPref, sidebarSplit?.fixedPane?.resolvedStyle.height ?? 0);
			StoreDimension(clientListHeightPref, mainSplit?.fixedPane?.resolvedStyle.height ?? 0);
			PlayerPrefs.Save();

			rootSplit = null;
			sidebarSplit = null;
			mainSplit = null;
		}

		private static void StoreDimension(string key, float dimension)
		{
			if (dimension > 0 && !float.IsNaN(dimension))
				PlayerPrefs.SetFloat(key, dimension);
		}

		private void StartMatchUnlessWarned()
		{
			if (matchStartWarnings.PresentWarningsFor(matchSettings.Settings)) return;
			MatchReferee.Instance?.QueueMatch(matchSettings.Settings);
		}

		private void OnMatchStateChanged(MatchState state)
		{
			bool playing = state != MatchState.NotPlaying;
			if (playing) matchStartWarnings.Dismiss();
			matchNav.SetModalPresented(playingPage, playing, 20);
		}

		private async Awaitable BeginRefreshLoop()
		{
			refreshCancellation?.Cancel();
			refreshCancellation?.Dispose();
			refreshCancellation = new CancellationTokenSource();
			CancellationToken token = refreshCancellation.Token;
			while (true)
			{
				await Awaitable.WaitForSecondsAsync(refreshIntervalSeconds, token);
				Refresh();
			}
		}

		private void RefreshConfigurationMessage()
		{
			headsetConfigurationStatus.text = configurationMessage?.GetLocalizedString() ?? "";
		}

		private void RefreshLocalizedCopy()
		{
			foreach (Column column in clientList.columns)
				column.title = MenuCopy.Get("OperatorMenu", "column." + column.name);
			sessionStateLabel.text = MenuCopy.Get("OperatorMenu", hostError != null ? "session.failed" :
				NetcodeManagement.State == NetcodeState.Connecting ? "session.starting" :
				NetcodeManagement.State == NetcodeState.Connected ? "session.hosting" : "session.stopped");
			RefreshConfigurationMessage();
			Refresh(refreshAllRows: true);
		}

		private void Refresh(bool refreshAllRows = false)
		{
			// The IP is what an operator reads out to the room, so it is shown whether or
			// not the session is up.
			string address = OperatorHost.LocalAddress;
			string sessionAddress = OperatorHost.GetSessionAddress(address);
			if (pinHeadsetsToHostToggle != null)
			{
				pinHeadsetsToHostToggle.text = string.IsNullOrEmpty(address)
					? MenuCopy.Get("OperatorMenu", "pin-headsets-to-host-toggle.label")
					: MenuCopy.Format("OperatorMenu", "pin-headsets-to-host-toggle.with-address", address);
			}

			sessionAddressLabel.text = hostError?.GetLocalizedString() ?? sessionAddress;
			RefreshQrPopupState(address, sessionAddress);
			RefreshClientList(refreshAllRows);
		}

		private void ShowQrPopup()
		{
			string address = OperatorHost.LocalAddress;
			string payload = OperatorQRCode.GetCurrentOperatorPayload(address);
			if (string.IsNullOrEmpty(payload))
				return;

			UpdateQrTexture(payload);
			string sessionAddress = OperatorHost.GetSessionAddress(address);
			qrPopupAddress.text = string.IsNullOrEmpty(sessionAddress) ? address ?? "" : sessionAddress;
			qrPopupVisible = true;
			qrPopupShownFrame = Time.frameCount;
			SetDisplayed(qrPopupBackdrop, true);
			qrPopupBackdrop.Focus();
		}

		private void HideQrPopup()
		{
			if (!qrPopupVisible)
				return;

			qrPopupVisible = false;
			if (qrPopupBackdrop != null)
				SetDisplayed(qrPopupBackdrop, false);
		}

		private void RefreshQrPopupState(string address, string sessionAddress)
		{
			string payload = OperatorQRCode.GetCurrentOperatorPayload(address);
			bool hasPayload = !string.IsNullOrEmpty(payload);
			showQrButton?.SetEnabled(hasPayload);

			if (!qrPopupVisible)
				return;

			if (!hasPayload)
			{
				HideQrPopup();
				return;
			}

			UpdateQrTexture(payload);
			qrPopupAddress.text = string.IsNullOrEmpty(sessionAddress) ? address ?? "" : sessionAddress;
		}

		private void UpdateQrTexture(string payload)
		{
			if (payload == qrPopupPayload && qrPopupTexture != null)
				return;

			if (qrPopupTexture != null)
				Destroy(qrPopupTexture);

			qrPopupTexture = OperatorQRCode.CreateTexture(payload);
			qrPopupPayload = payload;
			if (qrPopupImage != null)
				qrPopupImage.image = qrPopupTexture;
		}

		private void OnQrPopupPointerDown(PointerDownEvent evt)
		{
			HideQrPopup();
			evt.StopPropagation();
		}

		private void OnQrPopupKeyDown(KeyDownEvent evt)
		{
			HideQrPopup();
			evt.StopPropagation();
		}

		private void ConfigureClientList()
		{
			foreach (Column column in clientList.columns)
			{
				string columnName = column.name;
				column.makeCell = () =>
				{
					Label label = new();
					label.AddToClassList("client-cell");
					label.EnableInClassList("client-cell--name", columnName == "client");
					label.EnableInClassList("client-cell--status", columnName == "status");
					return label;
				};
				column.bindCell = (element, index) =>
					BindClientCell((Label)element, clients[index], columnName);
			}

			clientList.itemsSource = clients;
			clientList.selectionChanged += OnClientSelectionChanged;
		}

		private void OnClientSelectionChanged(IEnumerable<object> selectedItems)
		{
			foreach (object item in selectedItems)
			{
				if (item is not OperatorHost.ConnectedClient client)
					continue;

				Transform head = client.avatar != null
					? client.avatar.HeadTransform != null ? client.avatar.HeadTransform : client.avatar.transform
					: null;

				if (head == null || viewportCameraDriver == null)
				{
					followedClientId = null;
					clientList.SetSelectionWithoutNotify(Array.Empty<int>());
					return;
				}

				followedClientId = client.clientId;
				viewportCameraDriver.FocusOn(head);
				return;
			}
		}

		private void OnCameraFollowCleared()
		{
			followedClientId = null;
			clientList?.SetSelectionWithoutNotify(Array.Empty<int>());
		}

		/// <summary>The last values shown for an avatar, which can change without the client list changing.</summary>
		private readonly struct ClientRow
		{
			public readonly ulong id;
			private readonly bool? alive;
			private readonly byte team;
			private readonly int score;
			private readonly HeadsetTelemetry telemetry;

			public ClientRow(OperatorHost.ConnectedClient client)
			{
				id = client.clientId;
				PlayerAvatar avatar = client.avatar;
				alive = avatar == null ? null : avatar.IsAlive;
				team = avatar == null ? default : avatar.Team;
				score = avatar == null ? default : avatar.Score;
				telemetry = avatar == null ? default : avatar.Telemetry;
			}

			public bool HasSameValues(ClientRow other) =>
				alive == other.alive && team == other.team && score == other.score && telemetry.Equals(other.telemetry);
		}

		private void RefreshClientList(bool refreshAll)
		{
			OperatorHost.GetConnectedClients(clients);
			clients.RemoveAll(client => client.isThisServer);
			refreshAll |= clients.Count != displayedClients.Count;
			for (int i = 0; !refreshAll && i < clients.Count; i++)
				refreshAll = displayedClients[i].id != clients[i].clientId;

			if (refreshAll)
			{
				displayedClients.Clear();
				foreach (OperatorHost.ConnectedClient client in clients) displayedClients.Add(new ClientRow(client));
				clientList.RefreshItems();
				SyncFollowedClientSelection();
				return;
			}

			for (int i = 0; i < clients.Count; i++)
			{
				ClientRow current = new(clients[i]);
				if (current.HasSameValues(displayedClients[i])) continue;
				displayedClients[i] = current;
				clientList.RefreshItem(i);
			}
		}

		private void SyncFollowedClientSelection()
		{
			if (!followedClientId.HasValue)
				return;

			int index = clients.FindIndex(client => client.clientId == followedClientId.Value);
			if (index < 0)
			{
				followedClientId = null;
				viewportCameraDriver?.ClearFollow();
				clientList.SetSelectionWithoutNotify(Array.Empty<int>());
				return;
			}

			if (clientList.selectedIndex != index)
				clientList.SetSelectionWithoutNotify(new[] { index });
		}

		private static void BindClientCell(
			Label label, OperatorHost.ConnectedClient client, string columnName)
		{
			if (label.userData is string previousSeverity)
				label.RemoveFromClassList(previousSeverity);

			PlayerAvatar avatar = client.avatar;
			string text = "";
			string severity = null;

			if (columnName == "client")
				text = MenuCopy.Format("OperatorMenu", "client.name", client.clientId);
			else if (columnName == "status")
				text = client.isThisServer ? MenuCopy.Get("OperatorMenu", "client.server")
					: avatar == null ? MenuCopy.Get("OperatorMenu", "client.joining") : avatar.IsAlive ? "" : MenuCopy.Get("OperatorMenu", "client.down");
			else if (!client.isThisServer && avatar != null)
			{
				HeadsetTelemetry telemetry = avatar.Telemetry;
				(text, severity) = columnName switch
				{
					"battery" => (DescribeBattery(telemetry), BatteryChipClass(telemetry)),
					"alignment" => (DescribeAlignment(telemetry), AlignmentChipClass(telemetry)),
					"left-hand" => (DescribeTracking(telemetry.leftHandTracking),
						TrackingChipClass(telemetry.leftHandTracking)),
					"right-hand" => (DescribeTracking(telemetry.rightHandTracking),
						TrackingChipClass(telemetry.rightHandTracking)),
					"form-factor" => (DescribeFormFactor(telemetry.formFactor), null),
					"device" => (telemetry.deviceModel.ToString(), null),
					"team" => ($"{avatar.Team}", null),
					"score" => (MenuCopy.Format("OperatorMenu", "client.score", avatar.Score), null),
					_ => ("", null),
				};
			}

			label.text = text;
			label.tooltip = text;
			label.EnableInClassList("chip", severity != null);
			if (severity != null)
				label.AddToClassList(severity);
			label.userData = severity;
		}

		/// <summary>
		/// "rot" is a controller the headset can still orient but has lost the position of -
		/// out of camera view, or in the dark. It aims wrong long before it stops responding.
		/// </summary>
		private static string DescribeTracking(byte tracking)
		{
			if (tracking == HeadsetTelemetry.TrackingUnavailable)
				return MenuCopy.Get("OperatorMenu", "tracking.unavailable");

			InputTrackingState state = (InputTrackingState)tracking;
			bool hasPosition = (state & InputTrackingState.Position) != 0;
			bool hasRotation = (state & InputTrackingState.Rotation) != 0;

			if (hasPosition && hasRotation)
				return MenuCopy.Get("OperatorMenu", "tracking.ok");

			if (hasRotation)
				return MenuCopy.Get("OperatorMenu", "tracking.rotation");

			if (hasPosition)
				return MenuCopy.Get("OperatorMenu", "tracking.position");

			return MenuCopy.Get("OperatorMenu", "tracking.lost");
		}

		private static string TrackingChipClass(byte tracking)
		{
			if (tracking == HeadsetTelemetry.TrackingUnavailable)
				return "chip--unknown";

			InputTrackingState state = (InputTrackingState)tracking;
			InputTrackingState pose = InputTrackingState.Position | InputTrackingState.Rotation;

			if ((state & pose) == pose)
				return "chip--good";

			return state == InputTrackingState.None ? "chip--critical" : "chip--fair";
		}

		private static string DescribeFormFactor(DeviceFormFactor formFactor) => formFactor switch
		{
			DeviceFormFactor.XR => MenuCopy.Get("OperatorMenu", "form-factor.xr"),
			DeviceFormFactor.Mobile => MenuCopy.Get("OperatorMenu", "form-factor.mobile"),
			_ => "",
		};

		private static string DescribeBattery(HeadsetTelemetry telemetry)
		{
			if (!telemetry.BatteryIsKnown)
				return MenuCopy.Get("OperatorMenu", "battery.unknown");

			return telemetry.isCharging
				? MenuCopy.Format("OperatorMenu", "battery.charging", telemetry.batteryPercent)
				: MenuCopy.Format("OperatorMenu", "battery.percent", telemetry.batteryPercent);
		}

		private static string BatteryChipClass(HeadsetTelemetry telemetry)
		{
			if (!telemetry.BatteryIsKnown)
				return "chip--unknown";

			return telemetry.batteryPercent switch
			{
				>= 60 => "chip--good",
				>= 35 => "chip--fair",
				>= 15 => "chip--low",
				_ => "chip--critical",
			};
		}

		/// <summary>
		/// Reads as "aligned 3/4": how many of the references that headset can see agree with
		/// the alignment it is standing in.
		/// </summary>
		private static string DescribeAlignment(HeadsetTelemetry telemetry) => telemetry.alignment switch
		{
			ColocationAlignmentState.Localized => telemetry.constraintCount > 0
				? MenuCopy.Format("OperatorMenu", "alignment.count", telemetry.agreeingConstraintCount, telemetry.constraintCount)
				: MenuCopy.Get("OperatorMenu", "alignment.aligned"),
			ColocationAlignmentState.Searching => MenuCopy.Get("OperatorMenu", "alignment.searching"),
			ColocationAlignmentState.Lost => MenuCopy.Get("OperatorMenu", "alignment.lost"),
			_ => MenuCopy.Get("OperatorMenu", "alignment.inactive"),
		};

		private static string AlignmentChipClass(HeadsetTelemetry telemetry)
		{
			switch (telemetry.alignment)
			{
				case ColocationAlignmentState.Localized:
					// Aligned, but not every reference it can see agrees with where it stands.
					bool allAgree = telemetry.agreeingConstraintCount == telemetry.constraintCount;
					return allAgree ? "chip--good" : "chip--fair";

				case ColocationAlignmentState.Searching:
					return "chip--fair";

				case ColocationAlignmentState.Lost:
					return "chip--critical";

				default:
					return "chip--unknown";
			}
		}

		private static void SetDisplayed(VisualElement element, bool displayed)
		{
			element.style.display = displayed ? DisplayStyle.Flex : DisplayStyle.None;
		}
	}
}
