using System;
using Anaglyph.Menu;
using Anaglyph.Permissions;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	// UIDocument builds its visual tree at the default execution order, while the
	// three normal menu controllers initialize at 100.
	[DefaultExecutionOrder(50)]
	public sealed class GateMenu : MonoBehaviour
	{
		[SerializeField] private UIDocument permissionDocument;

		public enum AccessState { Permissions, Password, Granted }

		public AccessState Access { get; private set; }
		public bool HasCheckedPermissions { get; private set; }
		public event Action AccessChanged = delegate { };
		private bool passwordUnlocked;
		private bool requiredPermissionsGranted;
		private const string OptionalPermissionsSkippedKey = "GateMenu.OptionalPermissionsSkipped";
		// a permission dialog took the app's focus: a denial came from the user rather than from the system refusing to ask
		private bool focusLostDuringRequest;
		private bool limitedSupportAcknowledged;
		private string statusKey;
		private SessionDiscoveryController sessionDiscoveryController;
		private UIToolkitPanelXRSetup gatePanel;

		private NavView navView;
		private readonly AlertPresenter alerts = new();
		private Alert limitedSupportAlert;
		private NavPage passwordPage;
		private PermissionToggle scenePermission;
		private PermissionToggle cameraPermission;
		private PermissionToggle locationPermission;
		private PermissionToggle nearbyDevicesPermission;
		private PermissionToggle[] permissions;
		private Label statusLabel;
		private Button continueButton;
		private TextField passwordField;
		private Label passwordError;
		private Button unlockButton;

		private void Awake()
		{
			if (permissionDocument == null)
				throw new InvalidOperationException(
					"GateMenu requires a permission UIDocument.");

			sessionDiscoveryController =
				GetComponentInParent<SessionDiscoveryController>();
			if (sessionDiscoveryController == null)
				throw new InvalidOperationException(
					"GateMenu requires SessionConnectionController in its parent hierarchy.");
			gatePanel = GetComponent<UIToolkitPanelXRSetup>();
			if (gatePanel == null)
				throw new InvalidOperationException(
					"GateMenu requires UIToolkitPanelXRSetup on the same GameObject.");

			gatePanel.VisibleChanged += OnPanelVisibilityChanged;
		}

		private void OnEnable()
		{
			InitializeUI();
			MenuCopy.Changed += UpdateStatus;
			RefreshGate();
		}

		private void OnDisable()
		{
			MenuCopy.Changed -= UpdateStatus;
			DisposeUI();
		}

		private void OnDestroy()
		{
			if (gatePanel != null) gatePanel.VisibleChanged -= OnPanelVisibilityChanged;
			sessionDiscoveryController?.SetRequiredPermissionsGranted(false);
		}

		private void OnApplicationFocus(bool hasFocus)
		{
			if (!hasFocus) focusLostDuringRequest = true;
			else if (isActiveAndEnabled) RefreshGate();
		}

		private void OnApplicationPause(bool isPaused)
		{
			if (isPaused) focusLostDuringRequest = true;
			else if (isActiveAndEnabled) RefreshGate();
		}

		private void RefreshGate()
		{
			// scene and camera are headset permissions: a phone's AR runtime asks for its camera itself,
			// and a headset that can read neither depth nor camera has no use for either
			bool asksForNothing = Anaglyph.XR.HandheldAR.IsActive || CameraLessHeadset.IsThisDevice;
			scenePermission.authorization = asksForNothing
				? PermissionAuthorization.NotRequired
				: MetaPermissionChecks.CheckScene().authorization;
			cameraPermission.authorization = asksForNothing
				? PermissionAuthorization.NotRequired
				: MetaPermissionChecks.CheckPassthroughCamera().authorization;
			nearbyDevicesPermission.authorization = NetworkPermissionChecks.CheckNearbyDevices();
			RefreshLocation();

			bool mandatorySatisfied = true, optionalSatisfied = true;
			foreach (PermissionToggle permission in permissions)
			{
				if (permission.optional) optionalSatisfied &= IsSatisfied(permission.authorization);
				else mandatorySatisfied &= IsSatisfied(permission.authorization);
			}
			bool permissionsSatisfied = mandatorySatisfied &&
				(optionalSatisfied || PlayerPrefs.GetInt(OptionalPermissionsSkippedKey, 0) == 1);
			bool warnLimitedSupport = permissionsSatisfied && NeedsLimitedSupportWarning();
			bool firstCheck = !HasCheckedPermissions;
			requiredPermissionsGranted = permissionsSatisfied && !warnLimitedSupport;
			continueButton.style.display = mandatorySatisfied && !permissionsSatisfied ? DisplayStyle.Flex : DisplayStyle.None;
			if (!requiredPermissionsGranted) passwordUnlocked = false;
			HasCheckedPermissions = true;

			foreach (PermissionToggle permission in permissions)
				permission.Refresh();
			UpdateStatus();
			alerts.SetShown(limitedSupportAlert, warnLimitedSupport);
			sessionDiscoveryController.SetRequiredPermissionsGranted(requiredPermissionsGranted);
			RefreshAccess(firstCheck);
		}

		// with the system's location switch off the permission alone reads no access point
		private void RefreshLocation()
		{
			PermissionAuthorization authorization = NetworkPermissionChecks.CheckLocation();
			bool serviceOff = authorization == PermissionAuthorization.Granted && !NetworkPermissionChecks.IsLocationServiceOn();
			locationPermission.authorization = serviceOff ? PermissionAuthorization.Denied : authorization;
			locationPermission.openSettings = serviceOff ? NetworkPermissionChecks.OpenLocationSettings : null;
			if (serviceOff && statusKey == null) statusKey = LocationOffStatusKey;
			else if (!serviceOff && statusKey == LocationOffStatusKey) statusKey = null;
		}

		private const string LocationOffStatusKey = "permission.location-off";

		private void ContinueWithoutOptionalPermissions()
		{
			PlayerPrefs.SetInt(OptionalPermissionsSkippedKey, 1);
			PlayerPrefs.Save();
			RefreshGate();
		}

		/// <summary>Closing the menu or changing policy ends the password grant.</summary>
		public void ResetPasswordAccess()
		{
			passwordUnlocked = false;
			ClearPassword();
			RefreshAccess();
		}

		private void RefreshAccess(bool notify = false)
		{
			AccessState next = !requiredPermissionsGranted ? AccessState.Permissions
				: HeadsetConfiguration.MenuPasswordRequired && !passwordUnlocked
					? AccessState.Password : AccessState.Granted;
			bool changed = Access != next;
			Access = next;

			if (navView != null)
			{
				navView.SetModalPresented(passwordPage, Access == AccessState.Password, 1000);
				if (changed) ClearPassword();
				UpdatePasswordFocus();
			}
			if (changed || notify) AccessChanged.Invoke();
		}

		private void OnPanelVisibilityChanged(bool visible)
		{
			if (!visible) ClearPassword();
			UpdatePasswordFocus();
		}

		private void ClearPassword()
		{
			if (passwordField == null) return;
			passwordField.SetValueWithoutNotify("");
			passwordError.style.display = DisplayStyle.None;
		}

		private void UpdatePasswordFocus()
		{
			if (passwordField == null) return;
			if (gatePanel.IsVisible && Access == AccessState.Password) passwordField.Focus();
			else passwordField.Blur();
		}

		// Quest 2 and Quest Pro cannot measure depth, so they cannot map a room
		// themselves and depend on another player's headset streaming one to them.
		private bool NeedsLimitedSupportWarning()
		{
			return !limitedSupportAcknowledged && CameraLessHeadset.IsThisDevice;
		}

		private void OnLimitedSupportAcknowledged()
		{
			limitedSupportAcknowledged = true;
			RefreshGate();
		}

		private void InitializeUI()
		{
			if (navView != null)
				return;

			VisualElement root = permissionDocument.rootVisualElement;
			if (root == null)
				throw new InvalidOperationException(
					"GateMenu requires an enabled UIDocument with a visual tree.");

			// must happen before anything subscribes to Button.clicked
			root.MakeButtonsActOnPress();

			navView = NavView.RequireIn(root);
			passwordPage = navView.GetPage("password-page");
			limitedSupportAlert ??= new Alert
			{
				Title = MenuCopy.String("GateMenu", "GateLimitedSupportPage.navheader-2.title"),
				Body = MenuCopy.String("GateMenu", "GateLimitedSupportPage.label-4.text"),
				PrimaryText = MenuCopy.String("GateMenu", "GateLimitedSupportPage.acknowledge-limited-support-button.text"),
				Primary = OnLimitedSupportAcknowledged
			};
			alerts.Bind(navView);

			scenePermission = new PermissionToggle(
				Require<Toggle>(root, "scene-permission-toggle"),
				"permission.request-room", MetaPermissionChecks.RequestScenePermission, OnPermissionToggleChanged);
			cameraPermission = new PermissionToggle(
				Require<Toggle>(root, "camera-permission-toggle"),
				"permission.request-camera", MetaPermissionChecks.RequestPassthroughCameraPermission, OnPermissionToggleChanged);
			locationPermission = new PermissionToggle(
				Require<Toggle>(root, "location-permission-toggle"),
				"permission.request-location", NetworkPermissionChecks.RequestLocation, OnPermissionToggleChanged,
				optional: true);
			nearbyDevicesPermission = new PermissionToggle(
				Require<Toggle>(root, "nearby-devices-permission-toggle"),
				"permission.request-nearby-devices", NetworkPermissionChecks.RequestNearbyDevices, OnPermissionToggleChanged);
			permissions = new[] { scenePermission, cameraPermission, locationPermission, nearbyDevicesPermission };
			statusLabel = Require<Label>(root, "permission-status");
			passwordField = Require<TextField>(root, "menu-password-field");
			passwordField.isPasswordField = true;
			passwordError = Require<Label>(root, "menu-password-error");
			unlockButton = Require<Button>(root, "unlock-menu-button");
			unlockButton.clicked += SubmitPassword;
			continueButton = Require<Button>(root, "continue-permissions-button");
			continueButton.clicked += ContinueWithoutOptionalPermissions;
		}

		private void DisposeUI()
		{
			if (unlockButton != null) unlockButton.clicked -= SubmitPassword;
			if (continueButton != null) continueButton.clicked -= ContinueWithoutOptionalPermissions;
			continueButton = null;
			alerts.Unbind();
			unlockButton = null;
			if (permissions != null)
				foreach (PermissionToggle permission in permissions)
					permission.Unbind();

			navView = null;
			passwordPage = null;
			scenePermission = null;
			cameraPermission = null;
			locationPermission = null;
			nearbyDevicesPermission = null;
			permissions = null;
			statusLabel = null;
			passwordField = null;
			passwordError = null;
		}

		private void SubmitPassword()
		{
			if (Access != AccessState.Password || !gatePanel.IsVisible)
				return;

			if (HeadsetConfiguration.Instance == null ||
			    !HeadsetConfiguration.Instance.CheckMenuPassword(passwordField.value))
			{
				passwordError.style.display = DisplayStyle.Flex;
				passwordField.SetValueWithoutNotify("");
				passwordField.Focus();
				return;
			}

			passwordUnlocked = true;
			RefreshAccess();
		}

		private void OnPermissionToggleChanged(PermissionToggle permission)
		{
			if (permission.openSettings != null)
			{
				permission.openSettings();
				return;
			}
			if (permission.onlyInSettings)
			{
				AndroidPermissionChecks.OpenAppSettings();
				return;
			}

			permission.requestInFlight = true;
			focusLostDuringRequest = false;
			statusKey = permission.requestingStatusKey;
			RefreshGate();
			permission.request(result => OnPermissionRequestCompleted(permission, result));
		}

		private void OnPermissionRequestCompleted(PermissionToggle permission, PermissionRequestResult result)
		{
			permission.requestInFlight = false;
			permission.onlyInSettings = result.outcome == PermissionRequestOutcome.SystemNoLongerAsks;
			statusKey = MessageFor(result);
			// refused without showing a dialog: only its settings page can grant it now
			if (permission.onlyInSettings && !focusLostDuringRequest)
				AndroidPermissionChecks.OpenAppSettings();

			if (isActiveAndEnabled && permissions != null)
				RefreshGate();
		}

		private void UpdateStatus()
		{
			if (statusLabel == null)
				return;

			statusLabel.text = MenuCopy.Get("GateMenu", statusKey) ?? "";
			statusLabel.style.display =
				string.IsNullOrEmpty(statusKey)
					? DisplayStyle.None
					: DisplayStyle.Flex;
		}

		private static bool IsSatisfied(PermissionAuthorization authorization)
		{
			return authorization is
				PermissionAuthorization.Granted or
				PermissionAuthorization.NotRequired;
		}

		private sealed class PermissionToggle
		{
			public readonly Toggle toggle;
			public readonly string requestingStatusKey;
			public readonly Action<Action<PermissionRequestResult>> request;
			public readonly bool optional;
			// where the toggle leads instead of a permission request
			public Action openSettings;
			private readonly Action<PermissionToggle> changed;
			public PermissionAuthorization authorization;
			public bool requestInFlight;
			// the system stopped asking about it: its toggle opens the app's system settings instead
			public bool onlyInSettings;

			public PermissionToggle(Toggle toggle, string requestingStatusKey,
				Action<Action<PermissionRequestResult>> request, Action<PermissionToggle> changed, bool optional = false)
			{
				this.optional = optional;
				this.toggle = toggle;
				this.requestingStatusKey = requestingStatusKey;
				this.request = request;
				this.changed = changed;
				toggle.RegisterValueChangedCallback(OnValueChanged);
			}

			public void Unbind() => toggle.UnregisterValueChangedCallback(OnValueChanged);

			private void OnValueChanged(ChangeEvent<bool> change)
			{
				if (!change.newValue || requestInFlight) return;
				toggle.SetValueWithoutNotify(false);
				changed(this);
			}

			public void Refresh()
			{
				bool satisfied = IsSatisfied(authorization);
				toggle.SetValueWithoutNotify(satisfied);
				toggle.SetEnabled(!satisfied && !requestInFlight);
				toggle.EnableInClassList("permission-granted", satisfied);
				toggle.style.display = authorization == PermissionAuthorization.NotRequired ? DisplayStyle.None : DisplayStyle.Flex;
			}
		}

		private static string MessageFor(PermissionRequestResult result)
		{
			return result.outcome switch
			{
				PermissionRequestOutcome.Denied or
					PermissionRequestOutcome.Dismissed =>
					"permission.denied",
				PermissionRequestOutcome.SystemNoLongerAsks =>
					"permission.settings",
				PermissionRequestOutcome.Unavailable =>
					"permission.unavailable",
				PermissionRequestOutcome.AvailabilityUnknown =>
					"permission.unknown",
				_ => null
			};
		}
	}
}
