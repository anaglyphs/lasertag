using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Player;
using Anaglyph.Menu;
using Anaglyph.Permissions;
using Anaglyph.XR;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.XR.ARFoundation;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Checks access and binds the gate pages in the player menu.</summary>
	[DefaultExecutionOrder(50)]
	public sealed class GateMenu : MonoBehaviour
	{
		public enum AccessState { Permissions, Password, Granted }

		public AccessState Access { get; private set; }
		public bool HasCheckedPermissions { get; private set; }
		public event Action AccessChanged = delegate { };
		private bool passwordUnlocked;
		private bool requiredPermissionsGranted;
		private const string OptionalPermissionsSkippedKey = "GateMenu.OptionalPermissionsSkipped";
		private readonly HashSet<string> requestedPermissions = new();
		private PermissionToggle pendingPermission;
		// a permission dialog took the app's focus: a denial came from the user rather than from the system refusing to ask
		private bool focusLostDuringRequest;
		private bool paused;
		private bool limitedSupportAcknowledged;
		private string statusKey;
		private SessionDiscoveryController sessionDiscoveryController;
		private UIToolkitPanelXRSetup menuPanel;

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
			sessionDiscoveryController =
				GetComponentInParent<SessionDiscoveryController>();
			if (sessionDiscoveryController == null)
				throw new InvalidOperationException(
					"GateMenu requires SessionConnectionController in its parent hierarchy.");
			menuPanel = GetComponent<UIToolkitPanelXRSetup>();
			if (menuPanel == null)
				throw new InvalidOperationException(
					"GateMenu requires UIToolkitPanelXRSetup on the same GameObject.");

			menuPanel.VisibleChanged += OnPanelVisibilityChanged;
		}

		private void OnEnable()
		{
			InitializeUI();
			MenuCopy.Changed += UpdateStatus;
			if (HandheldAR.Runtime == HandheldAR.Provider.ARCore) ARSession.stateChanged += HandleSessionState;
			RefreshGate();
		}

		private void OnDisable()
		{
			passwordUnlocked = false;
			MenuCopy.Changed -= UpdateStatus;
			ARSession.stateChanged -= HandleSessionState;
			DisposeUI();
		}

		private void OnDestroy()
		{
			if (menuPanel != null) menuPanel.VisibleChanged -= OnPanelVisibilityChanged;
			sessionDiscoveryController?.SetRequiredPermissionsGranted(false);
		}

		private void OnApplicationFocus(bool hasFocus)
		{
			if (AppFocus.IsLoss(hasFocus)) focusLostDuringRequest = true;
			else if (isActiveAndEnabled) RefreshGate();
		}

		private void OnApplicationPause(bool isPaused)
		{
			paused = isPaused;
			if (isPaused) focusLostDuringRequest = true;
			else if (isActiveAndEnabled) RefreshGate();
		}

		private void HandleSessionState(ARSessionStateChangedEventArgs change)
		{
			if (cameraPermission.openSettings != null && change.state == ARSessionState.SessionTracking)
				RefreshGate();
		}

		private void RefreshGate()
		{
			bool needsHeadsetPermissions = !HandheldAR.IsActive && !CameraLessHeadset.IsThisDevice;
			scenePermission.authorization = needsHeadsetPermissions
				? MetaPermissionChecks.CheckScene().authorization
				: PermissionAuthorization.NotRequired;
			if (HandheldAR.Runtime == HandheldAR.Provider.ARCore)
			{
				// ARCore owns the initial camera prompt. The gate only checks its result.
				cameraPermission.authorization = AndroidPermissionChecks.CheckPermission(MetaPermissionChecks.AndroidCameraPermission).authorization;
				bool granted = IsSatisfied(cameraPermission.authorization);
				cameraPermission.openSettings = granted ? null : AndroidPermissionChecks.OpenAppSettings;
				cameraPermission.messageKey = granted ? null : "permission.phone-camera-settings";
				PlayerAvatarSpawner.Instance?.SetCameraAccess(granted);
			}
			else cameraPermission.authorization = needsHeadsetPermissions
				? MetaPermissionChecks.CheckPassthroughCamera().authorization
				: PermissionAuthorization.NotRequired;
			nearbyDevicesPermission.authorization = NetworkPermissionChecks.CheckNearbyDevices();
			RefreshLocation();

			bool mandatorySatisfied = true, optionalSatisfied = true;
			foreach (PermissionToggle permission in permissions)
			{
				if (permission.optional) optionalSatisfied &= IsSatisfied(permission.authorization);
				else mandatorySatisfied &= IsSatisfied(permission.authorization);
			}
			bool skipOptional = PlayerPrefs.GetInt(OptionalPermissionsSkippedKey, 0) == 1;
			bool permissionsSatisfied = mandatorySatisfied && (optionalSatisfied || skipOptional);
			bool warnLimitedSupport = permissionsSatisfied && NeedsLimitedSupportWarning();
			bool firstCheck = !HasCheckedPermissions;
			requiredPermissionsGranted = permissionsSatisfied && !warnLimitedSupport;
			continueButton.style.display = mandatorySatisfied && !permissionsSatisfied ? DisplayStyle.Flex : DisplayStyle.None;
			continueButton.SetEnabled(pendingPermission == null);
			if (!requiredPermissionsGranted) passwordUnlocked = false;
			HasCheckedPermissions = true;

			statusKey = pendingPermission?.requestingStatusKey;
			foreach (PermissionToggle permission in permissions)
			{
				permission.Refresh(pendingPermission == null && (cameraPermission.openSettings == null || permission == cameraPermission));
				statusKey ??= permission.messageKey;
			}
			UpdateStatus();
			alerts.SetShown(limitedSupportAlert, warnLimitedSupport);
			sessionDiscoveryController.SetRequiredPermissionsGranted(requiredPermissionsGranted);
			RefreshAccess(firstCheck);
			if (!permissionsSatisfied && pendingPermission == null && navView != null)
				navView.schedule.Execute(RequestNextPermission);
		}

		private void RequestNextPermission()
		{
			if (!isActiveAndEnabled || paused || !AppFocus.IsFocused || !menuPanel.IsVisible ||
			    Access != AccessState.Permissions || pendingPermission != null || cameraPermission.openSettings != null) return;

			foreach (PermissionToggle permission in permissions)
			{
				if (permission.authorization != PermissionAuthorization.Denied || permission.openSettings != null ||
				    requestedPermissions.Contains(permission.toggle.name)) continue;
				if (permission.optional && PlayerPrefs.GetInt(OptionalPermissionsSkippedKey, 0) == 1) continue;

				RequestPermission(permission, automatic: true);
				return;
			}
		}

		// with the system's location switch off the permission alone reads no access point
		private void RefreshLocation()
		{
			PermissionAuthorization authorization = NetworkPermissionChecks.CheckLocation();
			bool serviceOff = authorization == PermissionAuthorization.Granted && !NetworkPermissionChecks.IsLocationServiceOn();
			locationPermission.authorization = serviceOff ? PermissionAuthorization.Denied : authorization;
			locationPermission.openSettings = serviceOff ? NetworkPermissionChecks.OpenLocationSettings : null;
			if (serviceOff) locationPermission.messageKey = LocationOffStatusKey;
			else if (locationPermission.messageKey == LocationOffStatusKey) locationPermission.messageKey = null;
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
			}
			if (changed || notify) AccessChanged.Invoke();
			UpdatePasswordFocus();
		}

		private void OnPanelVisibilityChanged(bool visible)
		{
			if (!visible) ClearPassword();
			else if (Access == AccessState.Permissions) navView?.schedule.Execute(RequestNextPermission);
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
			if (menuPanel.IsVisible && Access == AccessState.Password) passwordField.Focus();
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

			VisualElement root = GetComponent<UIDocument>().rootVisualElement;
			if (root == null)
				throw new InvalidOperationException(
					"GateMenu requires an enabled UIDocument with a visual tree.");

			// must happen before anything subscribes to Button.clicked
			root = Require<VisualElement>(root, "gate-view");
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
			if (HandheldAR.Runtime == HandheldAR.Provider.ARCore)
				MenuCopy.SetBinding(cameraPermission.toggle, "text", "GateMenu", "permission.phone-camera");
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
			if (Access != AccessState.Password || !menuPanel.IsVisible)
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
			if (pendingPermission != null) return;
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

			RequestPermission(permission, automatic: false);
		}

		private void RequestPermission(PermissionToggle permission, bool automatic)
		{
			pendingPermission = permission;
			requestedPermissions.Add(permission.toggle.name);
			focusLostDuringRequest = false;
			RefreshGate();
			permission.request(result => OnPermissionRequestCompleted(permission, result, automatic));
		}

		private void OnPermissionRequestCompleted(PermissionToggle permission, PermissionRequestResult result, bool automatic)
		{
			pendingPermission = null;
			if (this == null || !isActiveAndEnabled || permissions == null) return;
			permission.onlyInSettings = result.outcome == PermissionRequestOutcome.SystemNoLongerAsks;
			permission.messageKey = MessageFor(result);
			// refused without showing a dialog: only its settings page can grant it now
			if (!automatic && permission.onlyInSettings && !focusLostDuringRequest)
				AndroidPermissionChecks.OpenAppSettings();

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
			public string messageKey;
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
				if (!change.newValue) return;
				toggle.SetValueWithoutNotify(false);
				changed(this);
			}

			public void Refresh(bool canRequest)
			{
				bool satisfied = IsSatisfied(authorization);
				if (satisfied)
				{
					messageKey = null;
					onlyInSettings = false;
				}
				toggle.SetValueWithoutNotify(satisfied);
				toggle.SetEnabled(!satisfied && canRequest);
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
