using System;
using Anaglyph.LaserTag.Interface.HUD;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using Anaglyph.VariableObjects;
using Anaglyph.XR;
using Anaglyph.XR.Input;
using Anaglyph.XR.UILayers;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using ScanOverlay = Anaglyph.LaserTag.MapEditor.ScanOverlay;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Positions the main menu and coordinates access, navigation and hand placement.</summary>
	public class MainMenuController : MonoBehaviour
	{
		private const string TriggerActionName = "OnFire";
		private const float PhoneDockSeconds = 0.267f;

		[SerializeField] private InputAction showMenuAction;

		[SerializeField] private float verticalOffset;
		[SerializeField] private float protectedMenuClickWindow = 0.8f;

		[SerializeField] private float radius = 1;
		[SerializeField] private float autoCloseDistance = 2f;
		[SerializeField] private UIToolkitPanelXRSetup gamePanel;
		[SerializeField] private Material worldMenuMaterial;
		[SerializeField, Min(0), Tooltip("XR title depth behind the controls. Zero keeps the title on the controls.")]
		private float titleDepthInMeters = 0.2f;
		[SerializeField] private UIDocument worldTitlePrefab;
		internal MenuWorldTitles WorldTitles { get; private set; }
		[SerializeField] private float transitionLength = 0.2f;
		[SerializeField] private AnimationCurve transitionCurve = AnimationCurve.EaseInOut(0, 0, 1, 1);

		[Tooltip("The game panel's size beside the off hand, as a share of its size in the menu")]
		[SerializeField] private float gamePanelScaleOnHand = 0.4f;
		[Tooltip("Distance from the off hand. Negative values put the palette between the hands.")]
		[SerializeField] private float gamePanelDistanceBesideHandInMeters = -0.15f;
		[SerializeField] private float gamePanelHandTransitionLength = 0.48f;
		[SerializeField] private float gamePanelReturnTransitionLength = 0.213f;
		[Tooltip("How far above the straight line the panel rises midway to the hand")]
		[SerializeField] private float gamePanelJumpHeightInMeters = 0.3f;

		[Tooltip("Faces the player on the back of the central menu")]
		[SerializeField] private UIToolkitPanelXRSetup secretsPanel;
		[SerializeField] private float secretsPanelGapBehindGamePanelInMeters = 0.01f;
		[SerializeField] private BoolObject infiniteGrenadesSetting;
		[SerializeField] private BoolObject hostExperimentalFeaturesSetting;

		[SerializeField, Tooltip("RGB colors the camera feed. Alpha sets how much of the tint to apply.")]
		private Color passthroughTintWhileOpen = new(0.53f, 0.5f, 1f);
		[SerializeField, Min(0f)] private float passthroughFadeSeconds = 0.2f;
		[SerializeField, ColorUsage(false)] private Color sceneTintWhileOpen = new(0.265f, 0.25f, 0.5f);
		[SerializeField] private Shader sceneTintShader;
		private static readonly int SceneTintId = Shader.PropertyToID("_SceneTint");
		private Material sceneTintMaterial;
		private float tintProgress;
		private float targetTintProgress;

		[SerializeField] private AudioSource audioSource;
		[SerializeField] private AudioClip openSound;
		[SerializeField] private AudioClip closeSound;
		[Tooltip("The game panel jumping to the off hand as a palette, or back to the menu")]
		[SerializeField] private AudioClip paletteTransitionSound;

		private Transform camTransform => MainXRRig.Camera.transform;

		private bool hasPose;
		private bool isWaitingForOpeningPose;
		private bool openingRequestsRecovery;
		private float transitionProgress;
		private float transitionStartProgress;
		private float transitionTime;
		private Vector3 gamePanelScale = Vector3.one;
		private bool inSession;
		// the eased share of the way from the menu to the hand
		private float gamePanelOnHandProgress;
		private float gamePanelOnHandProgressAtTransitionStart;
		private float jumpHeightAtTransitionStart;
		private float gamePanelHandTransitionTime = 1;
		private MapPaletteTransition mapTransition;
		private HandInput paletteHand;
		private GateMenu gateMenu;
		private VisualElement gateView;
		private VisualElement connectionView;
		private SessionDiscoveryController sessionDiscoveryController;
		private GateMenu.AccessState lastAccess;
		private GateMenu.AccessState displayedAccess;
		private bool initializedVisibility;
		private readonly UIEventBindings secretsBindings = new();
		private readonly StaticMenuLocalization staticCopy = new();
		private Toggle infiniteGrenadesToggle;
		private Toggle hostExperimentalFeaturesToggle;
		private int protectedMenuPressCount;
		private float firstProtectedMenuPressTime = float.NegativeInfinity;

		public bool IsVisible { get; private set; }
		public bool IsClosing => !IsVisible && transitionProgress > 0;

		public GateMenu Gate => gateMenu;
		public UIToolkitPanelXRSetup GamePanel => gamePanel;
		public bool SessionVisible { get; private set; }
		public event Action<bool> SessionVisibilityChanged = delegate { };

		/// <summary>
		/// The panel is the map palette, beside the off hand or docked to the bottom of the phone screen.
		/// </summary>
		public bool GamePanelOnHand { get; private set; }
		public bool PaletteCoveredByAlert => GamePanelOnHand &&
			(sessionNavigation?.CurrentPage is AlertPage || gameNavigation?.CurrentPage is AlertPage);

		public event Action GamePanelOnHandChanged = delegate { };
		/// <summary>The game panel is on its way to the hand, not there yet.</summary>
		public bool GamePanelIsJumpingToHand => GamePanelOnHand && gamePanelOnHandProgress < 1;
		/// <summary>The game panel landed: on the hand, or back in the menu.</summary>
		public event Action GamePanelJumpEnded = delegate { };
		/// <summary>The menu button was pressed while the game panel is on the hand.</summary>
		public event Action MenuRequestedWhileGamePanelOnHand = delegate { };

		private static HandInput OffHand => HandInput.Get(Dominance.Hand == Handedness.Left ? Handedness.Right : Handedness.Left);
		public static bool BothHandsAreTracked => IsTracked(Handedness.Left) && IsTracked(Handedness.Right);
		private static bool IsTracked(Handedness handedness) => HandInput.Get(handedness) is var hand && hand != null && hand.IsTracking;

		private float PaletteTransitionLength => !GamePanelOnHand ? gamePanelReturnTransitionLength
			: OnScreen ? PhoneDockSeconds : gamePanelHandTransitionLength;

		private float JumpHeight
		{
			get
			{
				float t = Mathf.SmoothStep(0, 1, gamePanelHandTransitionTime);
				float arc = GamePanelOnHand ? gamePanelJumpHeightInMeters * 4 * t * (1 - t) : 0;
				return jumpHeightAtTransitionStart * (1 - t) + arc;
			}
		}

		/// <summary>Coming back, the menu is placed in front of the player again.</summary>
		public void SetGamePanelOnHand(bool onHand)
		{
			if (GamePanelOnHand == onHand) return;
			// Reversing mid-jump starts the straight return at the current height.
			jumpHeightAtTransitionStart = JumpHeight;
			GamePanelOnHand = onHand;
			if (onHand) SelectSettings(false);
			float target = onHand ? 1 : 0;
			if (!SessionVisible || !inSession || !isActiveAndEnabled || PaletteTransitionLength <= 0)
				gamePanelOnHandProgress = target;
			gamePanelOnHandProgressAtTransitionStart = gamePanelOnHandProgress;
			gamePanelHandTransitionTime = gamePanelOnHandProgress == target ? 1 : 0;
			if (gamePanelHandTransitionTime == 1) ApplyPanelLayout();
			if (!onHand && IsVisible) SetPose();
			ApplyPanelVisibility();
			ApplyMenuPresentation();
			if (onHand && IsVisible) PlaySound(paletteTransitionSound);
			GamePanelOnHandChanged.Invoke();
		}

		/// <summary>Closes the menu at once: nothing animates shut, and a game panel on the hand does not fly back.</summary>
		public void CloseImmediately()
		{
			bool wasOnHand = GamePanelOnHand;
			mapTransition?.Finish();
			GamePanelOnHand = false;
			gamePanelOnHandProgress = 0;
			gamePanelHandTransitionTime = 1;
			transitionProgress = 0;
			isWaitingForOpeningPose = false;
			ApplyVisibility(false, false);
			if (tintProgress > 0)
			{
				tintProgress = 0;
				ApplyPassthroughTint();
			}
			if (wasOnHand) GamePanelOnHandChanged.Invoke();
		}

		public bool OnScreen { get; private set; }

		private NavView sessionNavigation;
		private NavView gameNavigation;
		private VisualElement matchPalette;
		private NavPage connectPage;
		private NavPage progressPage;
		private NavPage matchPage;
		private IVisualElementScheduledItem showProgress;
		private VisualElement settingsView;
		private NavPage settingsPage;
		private readonly UIEventBindings bindings = new();

		public bool SettingsSelected => sessionNavigation?.CurrentPage?.name is "settings-page" or "console-page";
		public bool MatchSelected => inSession && sessionNavigation?.CurrentPage == matchPage;

		public void SelectSettings(bool selected)
		{
			if (selected)
			{
				if (GamePanelOnHand) SetGamePanelOnHand(false);
				settingsPage.NavigateHere();
			}
			else if (SettingsSelected)
				sessionNavigation.GoToPage(inSession ? matchPage : connectPage);
		}

		private void BindNavigation()
		{
			UIDocument document = gamePanel.GetComponent<UIDocument>();
			VisualElement root = document.rootVisualElement;
			if (!OnScreen) root.style.unityMaterial = MaterialDefinition.FromMaterial(worldMenuMaterial);
			WorldTitles = new MenuWorldTitles(document, gamePanel.PanelSizeInLocalUnits, worldTitlePrefab);
			gateView = Require<VisualElement>(root, "gate-view");
			connectionView = Require<VisualElement>(root, "connection-view");
			settingsView = Require<VisualElement>(root, "settings-view");
			sessionNavigation = Require<NavView>(connectionView, "session-nav");
			connectPage = sessionNavigation.GetPage("home-page");
			settingsPage = sessionNavigation.GetPage("settings-page");
			progressPage = sessionNavigation.GetPage("session-page");
			matchPage = sessionNavigation.GetPage("match-session-page");
			gameNavigation = Require<NavView>(matchPage, "game-nav");
			matchPage.Query<Button>("open-settings-button").ForEach(button =>
				bindings.Click(button, () => SelectSettings(true)));
			matchPalette = Require<VisualElement>(matchPage, "match-palette");
			matchPalette.RegisterCallback<GeometryChangedEvent>(HandleMenuLayout);
			bindings.Navigation(sessionNavigation, HandlePaletteNavigation);
			bindings.Navigation(gameNavigation, HandlePaletteNavigation);
			NavView matchNavigation = Require<NavView>(matchPage, "match-nav");
			mapTransition = new MapPaletteTransition(gameNavigation, matchNavigation);
			bindings.Navigation(matchNavigation, page =>
			{
				if (SessionVisible && MatchSelected) mapTransition.Begin(page, OnScreen);
				else mapTransition.Finish();
			});
			SyncSessionPage(NetcodeManagement.State);
		}

		private void UnbindNavigation()
		{
			WorldTitles?.Dispose();
			WorldTitles = null;
			matchPalette?.UnregisterCallback<GeometryChangedEvent>(HandleMenuLayout);
			matchPalette = null;
			gameNavigation = null;
			mapTransition?.Finish();
			mapTransition = null;
			bindings.Dispose();
			showProgress?.Pause();
			showProgress = null;
			sessionNavigation = null;
			gateView = null;
			connectionView = null;
			settingsPage = null;
			settingsView = null;
		}

		/// <summary>
		/// The screen is beside the headset the player looks through: the menu is always open on it, and open
		/// it takes nothing from the game in the headset.
		/// </summary>
		public bool OnCompanionScreen { get; private set; }

		public void ShowOnScreen(bool besideHeadset = false)
		{
			OnScreen = true;
			gamePanel.GetComponent<UIDocument>().rootVisualElement.style.unityMaterial = StyleKeyword.Null;
			OnCompanionScreen = besideHeadset;
			if (inSession && sessionNavigation != null && sessionNavigation.CurrentPage == connectPage)
				sessionNavigation.GoToRootPage(matchPage);
			if (besideHeadset) ApplyVisibility(true, false);
			else ApplyPanelVisibility();
		}

		private void Awake()
		{
			if (gamePanel == null || !gamePanel.TryGetComponent(out gateMenu))
				throw new InvalidOperationException("MainMenuController requires a main panel with a GateMenu.");
			sessionDiscoveryController = GetComponent<SessionDiscoveryController>();
			if (sessionDiscoveryController == null)
				throw new InvalidOperationException("MainMenuController requires a SessionDiscoveryController.");
			if (secretsPanel == null)
				throw new InvalidOperationException("MainMenuController requires a secrets panel.");

			sceneTintMaterial = new Material(sceneTintShader);
			gamePanelScale = gamePanel.transform.localScale;
			secretsPanel.SetVisible(false);
			if (secretsPanel.TryGetComponent(out UnderlaidUIDocument secretsLayer)) secretsLayer.DrawPriority = 2;

			showMenuAction.performed += OnShowMenuPerformed;

			showMenuAction.Enable();

			ApplyPanelVisibility();
			ApplyPanelLayout();
		}

		private void OnShowMenuPerformed(InputAction.CallbackContext _) => RequestMenuToggle();

		internal void RequestMenuToggle()
		{
			if (GamePanelOnHand)
			{
				MenuRequestedWhileGamePanelOnHand.Invoke();
				return;
			}

			if (IsVisible || !HeadsetConfiguration.MenuPasswordRequired)
			{
				SmartToggleVisible();
				return;
			}

			float now = Time.unscaledTime;
			if (now - firstProtectedMenuPressTime > protectedMenuClickWindow)
			{
				protectedMenuPressCount = 0;
				firstProtectedMenuPressTime = now;
			}
			protectedMenuPressCount++;
			if (protectedMenuPressCount < 3)
				return;

			ResetProtectedMenuClicks();
			SetVisible(true);
		}

		private void OnAccessChanged()
		{
			GateMenu.AccessState previous = lastAccess;
			lastAccess = gateMenu.Access;
			if (!initializedVisibility)
			{
				if (!gateMenu.HasCheckedPermissions) return;
				initializedVisibility = true;
				SetVisibility(lastAccess == GateMenu.AccessState.Permissions ||
					!HeadsetConfiguration.MenuPasswordRequired, false);
			}
			else if (lastAccess == GateMenu.AccessState.Permissions && previous != lastAccess)
			{
				// Lost permissions need attention, even if the menu was closed.
				SetVisibility(true, false);
			}
			else ApplyPanelVisibility();
		}

		private void OnMenuAccessChanged()
		{
			ResetProtectedMenuClicks();
			if (HeadsetConfiguration.MenuPasswordRequired)
			{
				MapEditor.MapEditor.SetActive(false);
				if (!OnCompanionScreen && gateMenu.Access != GateMenu.AccessState.Permissions)
				{
					SetVisibility(false, false);
					return;
				}
			}
			sessionDiscoveryController.SetRecoveryMenuOpen(false);
			gateMenu.ResetPasswordAccess();
		}

		private void SyncSessionPage(NetcodeState state)
		{
			showProgress?.Pause();
			showProgress = null;
			inSession = state == NetcodeState.Connected;
			if (state == NetcodeState.Connecting)
			{
				// A fast local connection goes straight from the form to the match.
				showProgress = sessionNavigation.schedule.Execute(() => sessionNavigation.PresentModal(progressPage)).StartingIn(200);
				return;
			}

			// Resolve the destination under the modal so dismissal never flashes the previous page.
			if (inSession)
				sessionNavigation.GoToRootPage(matchPage);
			else if (sessionNavigation.History.Count > 0 && sessionNavigation.History[0] == matchPage)
				sessionNavigation.GoToRootPage(connectPage);

			sessionNavigation.DismissModal(progressPage);
		}

		private void OnNetworkStateChanged(NetcodeState state)
		{
			bool manualJoin = false;
			foreach (NavPage page in sessionNavigation.History)
				if (page.name == "manual-connect-page") manualJoin = true;
			SyncSessionPage(state);
			if (inSession && !manualJoin && !NetcodeManagement.IsHosting &&
				gateMenu.Access != GateMenu.AccessState.Permissions)
				SetVisibility(false, false);
			else if (state == NetcodeState.Disconnected && !IsVisible && !HeadsetConfiguration.MenuPasswordRequired)
				SetVisibility(true, false);
			else ApplyPanelVisibility();
			ApplyMenuPresentation();
		}

		private void OnDestroy()
		{
			Destroy(sceneTintMaterial);
			secretsBindings.Dispose();
			if (infiniteGrenadesToggle != null) infiniteGrenadesSetting.Changed -= OnInfiniteGrenadesChanged;
			if (hostExperimentalFeaturesToggle != null) hostExperimentalFeaturesSetting.Changed -= OnHostExperimentalFeaturesChanged;
			showMenuAction.performed -= OnShowMenuPerformed;
			showMenuAction.Disable();
		}

		private void OnApplicationPause(bool paused)
		{
			if (paused) return;

			if (IsVisible)
				SetPose();
		}

		private void Start()
		{
			BindSecrets();
			Subscribe();
			if (gateMenu.HasCheckedPermissions) OnAccessChanged();
			ApplyPanelLayout();
			ApplyPanelVisibility();
			ApplyMenuPresentation();
			SetPoseAfterStartupDelay().RunUntilCancelled();
		}

		private void BindSecrets()
		{
			VisualElement root = secretsPanel.GetComponent<UIDocument>().rootVisualElement;
			root.style.unityMaterial = MaterialDefinition.FromMaterial(worldMenuMaterial);
			infiniteGrenadesToggle = Require<Toggle>(root, "infinite-grenades-toggle");
			secretsBindings.Value(infiniteGrenadesToggle, change => infiniteGrenadesSetting.Value = change.newValue);
			infiniteGrenadesSetting.Changed += OnInfiniteGrenadesChanged;
			OnInfiniteGrenadesChanged(infiniteGrenadesSetting.Value);

			hostExperimentalFeaturesToggle = Require<Toggle>(root, "host-experimental-features-toggle");
			secretsBindings.Value(hostExperimentalFeaturesToggle, change => hostExperimentalFeaturesSetting.Value = change.newValue);
			hostExperimentalFeaturesSetting.Changed += OnHostExperimentalFeaturesChanged;
			OnHostExperimentalFeaturesChanged(hostExperimentalFeaturesSetting.Value);
		}

		private void OnInfiniteGrenadesChanged(bool enabled) => infiniteGrenadesToggle.SetValueWithoutNotify(enabled);

		private void OnHostExperimentalFeaturesChanged(bool enabled) => hostExperimentalFeaturesToggle.SetValueWithoutNotify(enabled);

		private bool MenuAtCenter => !OnScreen && !GamePanelOnHand && gamePanelOnHandProgress == 0;

		private void UpdateMenuFacing()
		{
			Camera viewer = MainXRRig.Camera;
			ApplyMenuSides(viewer != null ? viewer.transform.position : transform.position);
		}

		private void ApplyMenuSides(Vector3 viewerPosition)
		{
			Transform front = gamePanel.transform;
			bool behind = MenuAtCenter && Vector3.Dot(viewerPosition - front.position, front.forward) > 0;
			bool showSecrets = behind && displayedAccess == GateMenu.AccessState.Granted;
			gamePanel.SetVisible(IsVisible && !behind, IsClosing && !behind);
			secretsPanel.SetVisible(IsVisible && showSecrets, IsClosing && showSecrets);
		}

		private void Subscribe()
		{
			ScanOverlay.MaskedOpacityChanged += ApplyPassthroughTint;
			if (ScanOverlay.MaskedOpacity > 0) ApplyPassthroughTint();
			Dominance.Changed += UpdatePaletteHand;
			MainXRRig.Recentered += SetPose;
			gateMenu.AccessChanged += OnAccessChanged;
			HeadsetConfiguration.MenuAccessChanged += OnMenuAccessChanged;
			LeaveSessionWhenAsleep.LongSleepEnded += OnMenuAccessChanged;
			NetcodeManagement.StateChanged += OnNetworkStateChanged;
			BindNavigation();
			staticCopy.Bind(gamePanel.GetComponent<UIDocument>().rootVisualElement);
			staticCopy.Bind(secretsPanel.GetComponent<UIDocument>().rootVisualElement);
		}

		private async Awaitable SetPoseAfterStartupDelay()
		{
			await Awaitable.WaitForSecondsAsync(0.5f, destroyCancellationToken);
			if (IsVisible) SetPose();
		}

		private void OnEnable()
		{
			if (didStart) Subscribe();
			if (gateMenu.HasCheckedPermissions) OnAccessChanged();
			ApplyPanelLayout();
			ApplyPanelVisibility();
			ApplyMenuPresentation();
			HandInput.Registered += HandleHandRegistered;
			foreach (HandInput hand in HandInput.Hands.Values)
				HandleHandRegistered(hand);
		}

		private void OnDisable()
		{
			ScanOverlay.MaskedOpacityChanged -= ApplyPassthroughTint;
			Dominance.Changed -= UpdatePaletteHand;
			SetPaletteHand(null);
			staticCopy.Dispose();
			HandInput.Registered -= HandleHandRegistered;
			foreach (HandInput hand in HandInput.Hands.Values)
				if (FindTrigger(hand) is InputAction trigger)
					trigger.performed -= OnTriggerPerformed;
			UnbindNavigation();
			MainXRRig.Recentered -= SetPose;
			HeadsetConfiguration.MenuAccessChanged -= OnMenuAccessChanged;
			LeaveSessionWhenAsleep.LongSleepEnded -= OnMenuAccessChanged;
			NetcodeManagement.StateChanged -= OnNetworkStateChanged;
			ResetMenuPresentation();
			if (gateMenu == null) return;
			gateMenu.AccessChanged -= OnAccessChanged;
			transitionProgress = IsVisible ? 1 : 0;
			ApplyPanelVisibility();
			secretsPanel.SetVisible(false);
		}

		private void Update()
		{
			if (!OnScreen && IsVisible && hasPose && !GamePanelOnHand && NetcodeManagement.State == NetcodeState.Connected &&
				MainXRRig.Camera != null)
				CheckAutoCloseDistance(camTransform.position);

			float target = IsVisible ? 1 : 0;
			if (transitionProgress != target)
			{
				transitionTime = transitionLength <= 0 ? 1
					: Mathf.MoveTowards(transitionTime, 1, Time.unscaledDeltaTime / transitionLength);
				transitionProgress = transitionTime == 1 ? target
					: Mathf.Lerp(transitionStartProgress, target, transitionCurve.Evaluate(transitionTime));
				ApplyPanelLayout();
				if (!IsVisible && transitionProgress == 0) ApplyPanelVisibility();
			}

			// Limit the step so a slow frame while tools load cannot skip the flight or fade.
			float duration = PaletteTransitionLength;
			float step = transitionProgress > 0 && duration > 0
				? Mathf.Min(Time.unscaledDeltaTime, 1f / 30f) / duration : 1;
			float onHandTarget = GamePanelOnHand ? 1 : 0;
			if (gamePanelOnHandProgress != onHandTarget)
			{
				gamePanelHandTransitionTime = Mathf.MoveTowards(gamePanelHandTransitionTime, 1, step);
				gamePanelOnHandProgress = gamePanelHandTransitionTime == 1 ? onHandTarget
					: Mathf.SmoothStep(gamePanelOnHandProgressAtTransitionStart, onHandTarget, gamePanelHandTransitionTime);
				ApplyPanelLayout();
				if (gamePanelOnHandProgress == onHandTarget)
				{
					ApplyPanelVisibility();
					GamePanelJumpEnded.Invoke();
				}
			}
			// the hand moves every frame
			else if (gamePanelOnHandProgress > 0) ApplyPanelLayout();
			mapTransition?.Advance(step);

			if (IsVisible && MenuAtCenter) UpdateMenuFacing();
			bool fitTitles = (IsVisible || IsClosing) && (OnScreen || gamePanelOnHandProgress < 1);
			if (fitTitles || WorldTitles?.Enabled == true)
				WorldTitles?.Update(fitTitles && !OnScreen ? titleDepthInMeters : 0);

			if (tintProgress != targetTintProgress)
			{
				if (IsVisible && !OnScreen && gamePanelHandTransitionTime < 1)
					tintProgress = 1 - gamePanelOnHandProgress;
				else
					tintProgress = passthroughFadeSeconds <= 0f ? targetTintProgress
						: Mathf.MoveTowards(tintProgress, targetTintProgress, Time.unscaledDeltaTime / passthroughFadeSeconds);
				ApplyPassthroughTint();
				sceneTintMaterial.SetVector(SceneTintId, Color.Lerp(Color.white, sceneTintWhileOpen.linear, tintProgress));
			}

			if (tintProgress > 0) DrawSceneTint();
		}

		private void DrawSceneTint()
		{
			Camera viewer = MainXRRig.Camera;
			if (viewer == null) return;

			// The fullscreen triangle belongs only to the player's view, never the menu's mirror cameras.
			RenderParams parameters = new(sceneTintMaterial)
			{
				camera = viewer,
				worldBounds = new Bounds(viewer.transform.position, Vector3.one * viewer.farClipPlane)
			};
			Graphics.RenderPrimitives(parameters, MeshTopology.Triangles, 3);
		}

		private void ApplyPassthroughTint()
		{
			Color tint = passthroughTintWhileOpen;
			tint.a *= Mathf.Clamp01(tintProgress + ScanOverlay.MaskedOpacity);
			PassthroughStylingFeature.SetTintOverride(tint);
		}

		/// <summary>
		/// While open, weapons are put away, passthrough is tinted and rays always show. On the hand,
		/// the palette leaves scanned areas in full color.
		/// </summary>
		private void ApplyMenuPresentation()
		{
			// beside the headset the menu is always open: only the palette, whose objects the hands place, puts weapons away
			bool handsAreForTheMenu = OnCompanionScreen ? GamePanelOnHand : IsVisible;
			if (WeaponSwitcher.Instance != null) WeaponSwitcher.Instance.SetWeaponsPutAway(this, handsAreForTheMenu);
			bool menuHasThePlayersAttention = IsVisible && !GamePanelOnHand && !OnCompanionScreen;
			HandInput.RaysShownWithoutTarget = menuHasThePlayersAttention;
			targetTintProgress = menuHasThePlayersAttention ? 1f : 0f;
		}

		private void ResetMenuPresentation()
		{
			if (WeaponSwitcher.Instance != null) WeaponSwitcher.Instance.SetWeaponsPutAway(this, false);
			HandInput.RaysShownWithoutTarget = false;
			tintProgress = targetTintProgress = 0f;
			PassthroughStylingFeature.SetTintOverride(Color.clear);
		}

		// Registered fires on every enable of a hand, so drop any earlier subscription first
		private void HandleHandRegistered(HandInput hand)
		{
			if (GamePanelOnHand) UpdatePaletteHand();
			if (FindTrigger(hand) is not InputAction trigger) return;
			trigger.performed -= OnTriggerPerformed;
			trigger.performed += OnTriggerPerformed;
		}

		private static InputAction FindTrigger(HandInput hand) =>
			hand != null ? hand.Actions.FindAction(TriggerActionName) : null;

		/// <summary>A trigger pulled while that hand's ray is off the menu closes it, unless the game panel is on the hand.</summary>
		private void OnTriggerPerformed(InputAction.CallbackContext context)
		{
			if (!IsVisible || OnScreen || GamePanelOnHand || gateMenu.Access == GateMenu.AccessState.Permissions)
				return;

			foreach (HandInput hand in HandInput.Hands.Values)
			{
				if (FindTrigger(hand) != context.action) continue;
				if (!IsPartOfMenu(hand.RayHoveredDocument)) SetVisible(false);
				return;
			}
		}

		private bool IsPartOfMenu(UIDocument document) =>
			document != null && document.transform.IsChildOf(transform);

		internal void HandleOffPanelBack()
		{
			// Back deletes objects in the editor, including when the palette stays centered.
			if (!isActiveAndEnabled || !SessionVisible || !MenuAtCenter || MapEditor.MapEditor.IsActive) return;

			UIToolkitPanelXRSetup panel = gamePanel.IsVisible ? gamePanel : secretsPanel;
			if (!panel.IsVisible) return;
			VisualElement root = panel.GetComponent<UIDocument>().rootVisualElement;
			if (NavView.HandleBackButton(root, requirePointer: false) == NavView.PointerBackResult.AllAtFirstPage)
				SetVisible(false);
		}

		private void CheckAutoCloseDistance(Vector3 userPosition)
		{
			// Measure walking distance from the menu's placement origin, ignoring height.
			Vector3 offset = userPosition - transform.position;
			offset.y = 0;
			if (IsVisible && offset.sqrMagnitude > autoCloseDistance * autoCloseDistance)
				SetVisibility(false, false);
		}

		private void ApplyPanelLayout()
		{
			if (OnScreen) return;
			float onHandLerp = gamePanelOnHandProgress;
			Transform gamePanelTransform = gamePanel.transform;
			Pose besideHand = default;
			bool hasHandPose = onHandLerp > 0 && TryGetPoseBesideOffHand(out besideHand);
			if (hasHandPose && onHandLerp == 1 && GamePanelOnHand)
			{
				gamePanelTransform.SetPositionAndRotation(besideHand.position, besideHand.rotation);
				gamePanelTransform.localScale = gamePanelScale * gamePanelScaleOnHand;
				return;
			}

			float centerDistance = Mathf.Lerp(radius + 0.2f, radius, transitionProgress);
			// The front and rear menus share a top edge.
			float contentTop = secretsPanel.EdgeHeightAbovePivot(1);
			float panelTop = gamePanel.ContentSizeInLocalUnits.y * 0.5f * gamePanelScale.y;
			PlaceInCenterSlot(gamePanel, contentTop - panelTop, centerDistance);

			Vector3 scale = gamePanelScale;
			if (hasHandPose)
			{
				gamePanelTransform.SetPositionAndRotation(
					Vector3.Lerp(gamePanelTransform.position, besideHand.position, onHandLerp) + Vector3.up * JumpHeight,
					Quaternion.Slerp(gamePanelTransform.rotation, besideHand.rotation, onHandLerp));
				scale = Vector3.Lerp(scale, gamePanelScale * gamePanelScaleOnHand, onHandLerp * onHandLerp);
			}
			gamePanelTransform.localScale = scale;
			secretsPanel.transform.SetLocalPositionAndRotation(
				new Vector3(0, 0, centerDistance + secretsPanelGapBehindGamePanelInMeters), Quaternion.Euler(0, 180, 0));
		}

		/// <summary>
		/// Beside the off hand's controller, facing the player's head.
		/// A hand that loses tracking keeps its last pose.
		/// </summary>
		private bool TryGetPoseBesideOffHand(out Pose pose)
		{
			pose = default;
			HandInput offHand = OffHand;
			if (offHand == null || MainXRRig.Camera == null) return false;
			pose = HandHUDPositioner.PoseBesideHand(offHand, gamePanelDistanceBesideHandInMeters * HandHUDPositioner.ControllerSide);
			return true;
		}

		private static void PlaceInCenterSlot(UIToolkitPanelXRSetup panel, float height, float distance) =>
			panel.transform.SetLocalPositionAndRotation(new Vector3(0, height, distance), Quaternion.identity);

		private bool CheckIsInView()
		{
			if (OnScreen) return true;
			Vector3 viewPos = MainXRRig.Camera.WorldToViewportPoint(transform.position + transform.forward);

			return viewPos.x is > 0f and < 1f && viewPos.y is > 0f and < 1f && viewPos.z > 0;
		}

		/// <summary>
		/// Toggles visibility *on screen*. If the menu is visible but *off-screen*
		/// the menu is repositioned on-screen rather than toggled off.
		/// </summary>
		public void SmartToggleVisible()
		{
			bool isInView = CheckIsInView();

			if (!isInView && IsVisible)
				SetPose();
			else
				SetVisible(!IsVisible);
		}

		/// <summary>A deliberate menu request pauses pinned-host recovery attempts.</summary>
		public void SetVisible(bool shouldBeVisible)
		{
			if (shouldBeVisible && IsVisible && !CheckIsInView()) SetPose();
			SetVisibility(shouldBeVisible, shouldBeVisible);
		}

		/// <summary>Opening from fully closed waits for the end-of-frame pose; nothing changes until then.</summary>
		private void SetVisibility(bool visible, bool recoveryRequested)
		{
			ResetProtectedMenuClicks();
			bool opensFromClosed = visible && !IsVisible && transitionProgress == 0 && !OnScreen;
			if (opensFromClosed)
			{
				openingRequestsRecovery = recoveryRequested;
				if (!isWaitingForOpeningPose) SetPose();
				isWaitingForOpeningPose = true;
				return;
			}
			isWaitingForOpeningPose = false;
			ApplyVisibility(visible, recoveryRequested);
		}

		private void ApplyVisibility(bool visible, bool recoveryRequested)
		{
			visible |= OnCompanionScreen;
			bool changed = IsVisible != visible;
			IsVisible = visible;
			if (!isActiveAndEnabled || transitionLength <= 0) transitionProgress = visible ? 1 : 0;
			if (changed)
			{
				transitionStartProgress = transitionProgress;
				transitionTime = 0;
			}

			// The closing animation keeps the displayed page while the password relocks.
			ApplyPanelLayout();
			ApplyPanelVisibility();
			if (!visible) gateMenu.ResetPasswordAccess();
			sessionDiscoveryController.SetRecoveryMenuOpen(visible && recoveryRequested);
			ApplyMenuPresentation();
			if (!changed) return;
			PlaySound(visible ? openSound : closeSound);
		}

		private void PlaySound(AudioClip clip)
		{
			if (clip != null && audioSource != null && audioSource.isActiveAndEnabled) audioSource.PlayOneShot(clip);
		}

		private void HandleMenuLayout(GeometryChangedEvent _) => UpdatePanelInput();

		private void HandlePaletteNavigation(NavPage _)
		{
			if (GamePanelOnHand) UpdatePanelInput();
		}

		private void UpdatePaletteHand() =>
			SetPaletteHand(GamePanelOnHand && SessionVisible && !OnScreen && isActiveAndEnabled ? OffHand : null);

		private void SetPaletteHand(HandInput hand)
		{
			if (paletteHand == hand) return;
			if (paletteHand != null) paletteHand.ResumeUIPointers();
			paletteHand = hand;
			if (paletteHand != null) paletteHand.SuspendUIPointers();
		}

		private void UpdatePanelInput()
		{
			if (OnScreen) return;
			bool compact = SessionVisible && GamePanelOnHand && !GamePanelIsJumpingToHand &&
				!PaletteCoveredByAlert && matchPalette?.layout.width > 0;
			gamePanel.SetInputSize(compact ? matchPalette.layout.size : null);
		}

		private void ApplyPanelVisibility()
		{
			if (IsVisible) displayedAccess = gateMenu.Access;
			bool granted = displayedAccess == GateMenu.AccessState.Granted;
			if (gateView != null)
			{
				gateView.style.display = granted ? DisplayStyle.None : DisplayStyle.Flex;
				connectionView.style.display = granted ? DisplayStyle.Flex : DisplayStyle.None;
			}

			bool previouslyVisible = SessionVisible;
			SessionVisible = IsVisible && granted;
			UpdatePaletteHand();
			UpdatePanelInput();
			UpdateMenuFacing();
			if (SessionVisible != previouslyVisible) SessionVisibilityChanged.Invoke(SessionVisible);
		}

		private void ResetProtectedMenuClicks()
		{
			protectedMenuPressCount = 0;
			firstProtectedMenuPressTime = float.NegativeInfinity;
		}

		private void SetPose() => SetPoseAtEndOfFrame().RunUntilCancelled();

		private async Awaitable SetPoseAtEndOfFrame()
		{
			if (!OnScreen)
			{
				// Wait for placement before checking distance when opening or recentering.
				hasPose = false;

				await Awaitable.EndOfFrameAsync(destroyCancellationToken);
			}

			if (!OnScreen && MainXRRig.Camera != null)
			{
				Vector3 camPos = camTransform.position;
				transform.position = camPos + Vector3.up * verticalOffset;

				Vector3 f = camTransform.forward;
				f.y = 0;
				if (f.sqrMagnitude > 1e-6f)
					transform.forward = f;
				hasPose = true;
			}

			if (isWaitingForOpeningPose)
			{
				isWaitingForOpeningPose = false;
				ApplyVisibility(true, openingRequestsRecovery);
			}
		}
	}
}
