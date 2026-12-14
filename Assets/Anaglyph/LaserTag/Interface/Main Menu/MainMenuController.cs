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
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	public class MainMenuController : MonoBehaviour
	{
		private const string TriggerActionName = "OnFire";

		[SerializeField] private InputAction showMenuAction;

		[SerializeField] private float verticalOffset;
		[SerializeField] private float protectedMenuClickWindow = 0.8f;

		[SerializeField] private float radius = 1;
		[SerializeField] private float autoCloseDistance = 2f;
		[SerializeField] private UIToolkitPanelXRSetup connectionPanel;
		[SerializeField] private UIToolkitPanelXRSetup gamePanel;
		[SerializeField] private UIToolkitPanelXRSetup settingsPanel;
		[SerializeField] private float panelWidth = 0.6f;
		[SerializeField] private float transitionLength = 0.2f;
		[SerializeField] private AnimationCurve transitionCurve = AnimationCurve.EaseInOut(0, 0, 1, 1);
		[SerializeField] private float gamePanelScaleWhenAbsent = 0.8f;

		[Tooltip("The game panel's size beside the off hand, as a share of its size in the menu")]
		[SerializeField] private float gamePanelScaleOnHand = 0.4f;
		[Tooltip("From the off hand to the panel's center, away from the other hand")]
		[SerializeField] private float gamePanelDistanceBesideHandInMeters = 0.22f;
		[SerializeField] private float gamePanelHandTransitionLength = 0.35f;
		[Tooltip("How far above the straight line the panel rises at the middle of its jump to or from the hand")]
		[SerializeField] private float gamePanelJumpHeightInMeters = 0.3f;

		[Tooltip("On the back of the game panel, facing the other way: shown to a player who walks behind it")]
		[SerializeField] private UIToolkitPanelXRSetup secretsPanel;
		[SerializeField] private float secretsPanelGapBehindGamePanelInMeters = 0.1f;
		[SerializeField] private BoolObject hostPrototypeZombiesSetting;
		[SerializeField] private BoolObject infiniteGrenadesSetting;
		[SerializeField] private BoolObject hostExperimentalFeaturesSetting;

		[SerializeField] private UIToolkitPanelXRSetup statusBar;
		[SerializeField] private float barGapInMeters = 0.02f;

		[SerializeField, Range(0f, 1f)] private float passthroughBrightnessWhileOpen = 0.35f;
		[SerializeField, Min(0f)] private float passthroughFadeSeconds = 0.2f;
		private float passthroughBrightness = 1f;
		private float targetPassthroughBrightness = 1f;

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
		// the game panel shows only in a session, in the center; without it the other two close the gap
		private Vector3 gamePanelScale = Vector3.one;
		private float gamePanelPresence;
		private bool inSession;
		// the eased share of the way from the menu to the hand
		private float gamePanelOnHandProgress;
		private float gamePanelOnHandProgressAtTransitionStart;
		private float gamePanelHandTransitionTime = 1;
		// the connection and settings panels step away for the hand panel at the menu's usual pace
		private float otherPanelsAwayProgress;
		private GateMenu gateMenu;
		private UIToolkitPanelXRSetup gatePanel;
		private SessionDiscoveryController sessionDiscoveryController;
		private GateMenu.AccessState lastAccess;
		private GateMenu.AccessState displayedAccess;
		private bool initializedVisibility;
		private readonly UIEventBindings secretsBindings = new();
		private Toggle hostPrototypeZombiesToggle;
		private Toggle infiniteGrenadesToggle;
		private Toggle hostExperimentalFeaturesToggle;
		private int protectedMenuPressCount;
		private float firstProtectedMenuPressTime = float.NegativeInfinity;

		public bool IsVisible { get; private set; }
		public bool IsClosing => !IsVisible && transitionProgress > 0;

		public GateMenu Gate => gateMenu;
		public UIToolkitPanelXRSetup ConnectionPanel => connectionPanel;
		public UIToolkitPanelXRSetup GamePanel => gamePanel;
		public UIToolkitPanelXRSetup SettingsPanel => settingsPanel;
		public event Action VisibilityChanged = delegate { };

		/// <summary>
		/// The game panel has left the menu for the player's off hand, as a palette: the other panels are away
		/// and the room is the player's to work in. On a phone the panel is the palette where it is, and the
		/// screen docks it along its bottom edge.
		/// </summary>
		public bool GamePanelOnHand { get; private set; }

		// where panels overlap in a headset: the game panel is behind its neighbours only while coming in or out
		private const int BehindOtherPanels = -1, InFrontOfOtherPanels = 1, InFrontOfEverything = 2;
		private UnderlaidUIDocument gamePanelLayer;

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

		/// <summary>Coming back, the menu is placed in front of the player again.</summary>
		public void SetGamePanelOnHand(bool onHand)
		{
			if (GamePanelOnHand == onHand) return;
			GamePanelOnHand = onHand;
			// a screen has no flight to wait for
			if (OnScreen) gamePanelOnHandProgress = otherPanelsAwayProgress = onHand ? 1 : 0;
			gamePanelOnHandProgressAtTransitionStart = gamePanelOnHandProgress;
			gamePanelHandTransitionTime = 0;
			if (!onHand && IsVisible) SetPose();
			ApplyPanelVisibility();
			ApplyMenuPresentation();
			if (IsVisible) PlaySound(paletteTransitionSound);
			GamePanelOnHandChanged.Invoke();
		}

		/// <summary>Closes the menu at once: nothing animates shut, and a game panel on the hand does not fly back.</summary>
		public void CloseImmediately()
		{
			bool wasOnHand = GamePanelOnHand;
			GamePanelOnHand = false;
			gamePanelOnHandProgress = 0;
			gamePanelHandTransitionTime = 1;
			otherPanelsAwayProgress = 0;
			transitionProgress = 0;
			isWaitingForOpeningPose = false;
			ApplyVisibility(false, false);
			if (wasOnHand) GamePanelOnHandChanged.Invoke();
		}

		/// <summary>
		/// On a phone the panels are flat on the screen, one at a time: none are placed in the room, none
		/// close because the player walked off, and only <see cref="ScreenPanel"/> shows.
		/// </summary>
		public bool OnScreen { get; private set; }

		private UIToolkitPanelXRSetup screenPanel;

		/// <summary>The panel that shows while <see cref="OnScreen"/>.</summary>
		public UIToolkitPanelXRSetup ScreenPanel
		{
			get => screenPanel;
			set
			{
				if (!IsPanelAvailable(value)) return;
				screenPanel = value;
				ApplyPanelVisibility();
			}
		}

		/// <summary>The game panel is available only in a session.</summary>
		public bool IsPanelAvailable(UIToolkitPanelXRSetup panel) => panel != gamePanel || inSession;

		/// <summary>
		/// The screen is beside the headset the player looks through: the menu is always open on it, and open
		/// it takes nothing from the game in the headset.
		/// </summary>
		public bool OnCompanionScreen { get; private set; }

		public void ShowOnScreen(UIToolkitPanelXRSetup initialPanel, bool besideHeadset = false)
		{
			OnScreen = true;
			OnCompanionScreen = besideHeadset;
			screenPanel = connectionPanel;
			ScreenPanel = initialPanel;
			if (besideHeadset) ApplyVisibility(true, false);
		}

		private void Awake()
		{
			gateMenu = GetComponentInChildren<GateMenu>(true);
			if (gateMenu == null)
				throw new InvalidOperationException(
					"MainMenuController requires a GateMenu in its child hierarchy.");

			gatePanel = gateMenu.GetComponent<UIToolkitPanelXRSetup>();
			sessionDiscoveryController = GetComponent<SessionDiscoveryController>();
			if (gatePanel == null || sessionDiscoveryController == null)
				throw new InvalidOperationException(
					"MainMenuController requires a gate panel and SessionConnectionController.");
			if (connectionPanel == null || gamePanel == null || settingsPanel == null)
				throw new InvalidOperationException("MainMenuController requires its connection, game and settings panels.");
			if (statusBar == null || secretsPanel == null)
				throw new InvalidOperationException("MainMenuController requires a status bar and a secrets panel.");

			gamePanelScale = gamePanel.transform.localScale;
			secretsPanel.SetVisible(false);
			gamePanelLayer = gamePanel.GetComponent<UnderlaidUIDocument>();
			if (secretsPanel.TryGetComponent(out UnderlaidUIDocument secretsLayer)) secretsLayer.DrawPriority = InFrontOfEverything;

			showMenuAction.performed += OnShowMenuPerformed;

			showMenuAction.Enable();

			ApplyPanelVisibility();
			ApplyPanelLayout();
		}

		private void OnShowMenuPerformed(InputAction.CallbackContext _)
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
			if (HeadsetConfiguration.MenuPasswordRequired &&
				gateMenu.Access != GateMenu.AccessState.Permissions)
				SetVisibility(false, false);
			else gateMenu.ResetPasswordAccess();
		}

		private void OnNetworkStateChanged(NetcodeState state)
		{
			bool wasInSession = inSession;
			inSession = state == NetcodeState.Connected;
			if (!IsPanelAvailable(screenPanel)) ScreenPanel = connectionPanel;
			if (state == NetcodeState.Connected && !NetcodeManagement.IsHosting &&
				gateMenu.Access != GateMenu.AccessState.Permissions)
				SetVisibility(false, false);
			else if (state == NetcodeState.Disconnected && !IsVisible && !HeadsetConfiguration.MenuPasswordRequired)
				SetVisibility(true, false);
			else ApplyPanelVisibility();
			ApplyMenuPresentation();
		}

		private void OnDestroy()
		{
			secretsBindings.Dispose();
			if (hostPrototypeZombiesToggle != null) hostPrototypeZombiesSetting.Changed -= OnHostPrototypeZombiesChanged;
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
			gamePanelPresence = inSession ? 1 : 0;
			if (gateMenu.HasCheckedPermissions) OnAccessChanged();
			ApplyPanelLayout();
			ApplyPanelVisibility();
			ApplyMenuPresentation();
			SetPoseAfterStartupDelay().RunUntilCancelled();
		}

		private void BindSecrets()
		{
			VisualElement root = secretsPanel.GetComponent<UIDocument>().rootVisualElement;
			hostPrototypeZombiesToggle = Require<Toggle>(root, "host-prototype-zombies-toggle");
			secretsBindings.Value(hostPrototypeZombiesToggle, change => hostPrototypeZombiesSetting.Value = change.newValue);
			hostPrototypeZombiesSetting.Changed += OnHostPrototypeZombiesChanged;
			OnHostPrototypeZombiesChanged(hostPrototypeZombiesSetting.Value);

			infiniteGrenadesToggle = Require<Toggle>(root, "infinite-grenades-toggle");
			secretsBindings.Value(infiniteGrenadesToggle, change => infiniteGrenadesSetting.Value = change.newValue);
			infiniteGrenadesSetting.Changed += OnInfiniteGrenadesChanged;
			OnInfiniteGrenadesChanged(infiniteGrenadesSetting.Value);

			hostExperimentalFeaturesToggle = Require<Toggle>(root, "host-experimental-features-toggle");
			secretsBindings.Value(hostExperimentalFeaturesToggle, change => hostExperimentalFeaturesSetting.Value = change.newValue);
			hostExperimentalFeaturesSetting.Changed += OnHostExperimentalFeaturesChanged;
			OnHostExperimentalFeaturesChanged(hostExperimentalFeaturesSetting.Value);
		}

		private void OnHostPrototypeZombiesChanged(bool enabled) => hostPrototypeZombiesToggle.SetValueWithoutNotify(enabled);

		private void OnInfiniteGrenadesChanged(bool enabled) => infiniteGrenadesToggle.SetValueWithoutNotify(enabled);

		private void OnHostExperimentalFeaturesChanged(bool enabled) => hostExperimentalFeaturesToggle.SetValueWithoutNotify(enabled);

		private bool IsCameraBehindGamePanel()
		{
			Camera viewer = MainXRRig.Camera;
			if (viewer == null) return false;
			Transform front = gamePanel.transform;
			return Vector3.Dot(viewer.transform.position - front.position, front.forward) > 0;
		}

		private void Subscribe()
		{
			MainXRRig.Recentered += SetPose;
			gateMenu.AccessChanged += OnAccessChanged;
			HeadsetConfiguration.MenuAccessChanged += OnMenuAccessChanged;
			NetcodeManagement.StateChanged += OnNetworkStateChanged;
			inSession = NetcodeManagement.State == NetcodeState.Connected;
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
			HandInput.Registered += ListenForTrigger;
			foreach (HandInput hand in HandInput.Hands.Values)
				ListenForTrigger(hand);
		}

		private void OnDisable()
		{
			HandInput.Registered -= ListenForTrigger;
			foreach (HandInput hand in HandInput.Hands.Values)
				if (FindTrigger(hand) is InputAction trigger)
					trigger.performed -= OnTriggerPerformed;
			MainXRRig.Recentered -= SetPose;
			HeadsetConfiguration.MenuAccessChanged -= OnMenuAccessChanged;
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
				transitionProgress = transitionLength <= 0 ? target
					: Mathf.MoveTowards(transitionProgress, target, Time.unscaledDeltaTime / transitionLength);
				ApplyPanelLayout();
				if (!IsVisible && transitionProgress == 0) ApplyPanelVisibility();
			}

			float presenceTarget = inSession ? 1 : 0;
			if (gamePanelPresence != presenceTarget)
			{
				// nothing to watch while the menu is closed or flat on a screen
				bool animated = !OnScreen && transitionProgress > 0 && transitionLength > 0;
				gamePanelPresence = !animated ? presenceTarget
					: Mathf.MoveTowards(gamePanelPresence, presenceTarget, Time.unscaledDeltaTime / transitionLength);
				ApplyPanelLayout();
				if (gamePanelPresence == presenceTarget) ApplyPanelVisibility();
			}

			float onHandTarget = GamePanelOnHand ? 1 : 0;
			if (otherPanelsAwayProgress != onHandTarget)
			{
				bool animated = transitionProgress > 0 && transitionLength > 0;
				otherPanelsAwayProgress = !animated ? onHandTarget
					: Mathf.MoveTowards(otherPanelsAwayProgress, onHandTarget, Time.unscaledDeltaTime / transitionLength);
				ApplyPanelLayout();
				if (otherPanelsAwayProgress == onHandTarget) ApplyPanelVisibility();
			}

			if (gamePanelOnHandProgress != onHandTarget)
			{
				bool animated = transitionProgress > 0 && gamePanelHandTransitionLength > 0;
				gamePanelHandTransitionTime = !animated ? 1
					: Mathf.MoveTowards(gamePanelHandTransitionTime, 1, Time.unscaledDeltaTime / gamePanelHandTransitionLength);
				// the curve plays forward both ways
				gamePanelOnHandProgress = gamePanelHandTransitionTime == 1 ? onHandTarget
					: Mathf.Lerp(gamePanelOnHandProgressAtTransitionStart, onHandTarget, transitionCurve.Evaluate(gamePanelHandTransitionTime));
				ApplyPanelLayout();
				if (gamePanelOnHandProgress == onHandTarget)
				{
					ApplyPanelVisibility();
					GamePanelJumpEnded.Invoke();
				}
			}
			// the hand moves every frame
			else if (gamePanelOnHandProgress > 0) ApplyPanelLayout();

			secretsPanel.SetVisible(gamePanel.IsVisible && gamePanel.IsPlacedInWorld && gamePanelOnHandProgress == 0 &&
				IsCameraBehindGamePanel());

			if (passthroughBrightness != targetPassthroughBrightness)
			{
				passthroughBrightness = passthroughFadeSeconds <= 0f ? targetPassthroughBrightness
					: Mathf.MoveTowards(passthroughBrightness, targetPassthroughBrightness, Time.unscaledDeltaTime / passthroughFadeSeconds);
				PassthroughStylingFeature.SetBrightness(passthroughBrightness);
			}
		}

		/// <summary>
		/// While open, weapons are put away, passthrough is dimmed and rays always show. The dimming and rays lift
		/// while the game panel is on the hand: the room is then what the player works in.
		/// </summary>
		private void ApplyMenuPresentation()
		{
			// beside the headset the menu is always open: only the palette, whose objects the hands place, puts weapons away
			bool handsAreForTheMenu = OnCompanionScreen ? GamePanelOnHand : IsVisible;
			if (WeaponSwitcher.Instance != null) WeaponSwitcher.Instance.SetWeaponsPutAway(this, handsAreForTheMenu);
			bool menuHasThePlayersAttention = IsVisible && !GamePanelOnHand && !OnCompanionScreen;
			HandInput.RaysShownWithoutTarget = menuHasThePlayersAttention;
			targetPassthroughBrightness = menuHasThePlayersAttention ? passthroughBrightnessWhileOpen : 1f;
		}

		private void ResetMenuPresentation()
		{
			if (WeaponSwitcher.Instance != null) WeaponSwitcher.Instance.SetWeaponsPutAway(this, false);
			HandInput.RaysShownWithoutTarget = false;
			passthroughBrightness = targetPassthroughBrightness = 1f;
			PassthroughStylingFeature.SetBrightness(1f);
		}

		// Registered fires on every enable of a hand, so drop any earlier subscription first
		private void ListenForTrigger(HandInput hand)
		{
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
			float lerp = transitionCurve.Evaluate(transitionProgress);
			float gamePanelLerp = transitionCurve.Evaluate(gamePanelPresence);
			if (gamePanelLayer != null)
				gamePanelLayer.DrawPriority = gamePanelPresence < 1 ? BehindOtherPanels : InFrontOfOtherPanels;
			float panelWidthsBesideCenter = Mathf.Lerp(0.5f, 1, gamePanelLerp);
			float onHandLerp = gamePanelOnHandProgress;
			// the other panels step back, as when closing, while the game panel is on the hand
			float besideLerp = lerp * (1 - transitionCurve.Evaluate(otherPanelsAwayProgress));
			PlaceAroundPlayer(connectionPanel, -panelWidthsBesideCenter, besideLerp, 0);
			PlaceAroundPlayer(settingsPanel, panelWidthsBesideCenter, besideLerp, 0);
			PlaceAroundPlayer(gamePanel, 0, lerp, (1 - gamePanelLerp) * 0.2f);
			Transform gamePanelTransform = gamePanel.transform;
			Vector3 scale = gamePanelScale * Mathf.Lerp(gamePanelScaleWhenAbsent, 1, gamePanelLerp);
			if (onHandLerp > 0 && TryGetPoseBesideOffHand(out Pose besideHand))
			{
				// a jump: up and over in an arc, shrinking mostly on the way down
				float heightOfArc = gamePanelJumpHeightInMeters * 4 * onHandLerp * (1 - onHandLerp);
				gamePanelTransform.SetPositionAndRotation(
					Vector3.Lerp(gamePanelTransform.position, besideHand.position, onHandLerp) + Vector3.up * heightOfArc,
					Quaternion.Slerp(gamePanelTransform.rotation, besideHand.rotation, onHandLerp));
				scale = Vector3.Lerp(scale, gamePanelScale * gamePanelScaleOnHand, onHandLerp * onHandLerp);
			}
			gamePanelTransform.localScale = scale;
			secretsPanel.transform.SetPositionAndRotation(
				gamePanelTransform.position + gamePanelTransform.forward * secretsPanelGapBehindGamePanelInMeters,
				gamePanelTransform.rotation * Quaternion.Euler(0, 180, 0));
			// The permission/password panel occupies the center slot independently.
			float centerDistance = Mathf.Lerp(radius + 0.2f, radius, lerp);
			gateMenu.transform.localPosition = new Vector3(0, 0, centerDistance);

			float statusBarBottom = gatePanel.EdgeHeightAbovePivot(1) + barGapInMeters;
			PlaceInCenterSlot(statusBar, statusBarBottom - statusBar.EdgeHeightAbovePivot(-1), centerDistance);
		}

		private void PlaceAroundPlayer(UIToolkitPanelXRSetup panel, float panelWidthsFromCenter, float openLerp, float extraDistance)
		{
			float closedDistance = radius + Mathf.Abs(panelWidthsFromCenter) * 0.2f + 0.2f;
			float distance = Mathf.Lerp(closedDistance, radius, openLerp) + extraDistance;
			float angle = Mathf.Lerp(0, panelWidthsFromCenter * panelWidth / radius, openLerp);
			Vector3 position = new(Mathf.Sin(angle) * distance, 0, Mathf.Cos(angle) * distance);
			panel.transform.localPosition = position;
			panel.transform.forward = transform.TransformDirection(position);
		}

		/// <summary>
		/// Beside the off hand's controller, on the side away from the other hand, facing the player's head.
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

			// Apply the close before resetting access: the animation retains the
			// panels that were displayed, rather than switching to a password prompt.
			ApplyPanelLayout();
			ApplyPanelVisibility();
			if (!visible) gateMenu.ResetPasswordAccess();
			sessionDiscoveryController.SetRecoveryMenuOpen(visible && recoveryRequested);
			ApplyMenuPresentation();
			if (!changed) return;
			PlaySound(visible ? openSound : closeSound);
			VisibilityChanged.Invoke();
		}

		private void PlaySound(AudioClip clip)
		{
			if (clip != null && audioSource != null && audioSource.isActiveAndEnabled) audioSource.PlayOneShot(clip);
		}

		private void ApplyPanelVisibility()
		{
			if (IsVisible) displayedAccess = gateMenu.Access;
			bool showMenu = displayedAccess == GateMenu.AccessState.Granted;
			ApplyMenuPanelVisibility(connectionPanel, showMenu);
			ApplyMenuPanelVisibility(settingsPanel, showMenu);
			ApplyMenuPanelVisibility(gamePanel, showMenu);
			gatePanel.SetVisible(IsVisible && !showMenu, IsClosing && !showMenu);
			bool showStatusBar = !OnScreen && !GamePanelOnHand;
			statusBar.SetVisible(IsVisible && showStatusBar, IsClosing && showStatusBar);
		}

		private void ApplyMenuPanelVisibility(UIToolkitPanelXRSetup panel, bool showMenu)
		{
			bool shown = showMenu && (!OnScreen || panel == screenPanel);
			bool usable = shown && IsPanelAvailable(panel);
			bool leaving = shown && !usable && gamePanelPresence > 0;
			bool awayForHandPanel = usable && GamePanelOnHand && panel != gamePanel;
			bool steppingBack = awayForHandPanel && otherPanelsAwayProgress < 1;
			panel.SetVisible(IsVisible && usable && !awayForHandPanel,
				IsClosing && usable && !awayForHandPanel || (leaving || steppingBack) && (IsVisible || IsClosing));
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
