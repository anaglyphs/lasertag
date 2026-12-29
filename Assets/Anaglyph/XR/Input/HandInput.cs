using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using UnityEngine.XR.Interaction.Toolkit.Interactors.Visuals;

namespace Anaglyph.XR.Input
{
	public enum Handedness
	{
		Left,
		Right
	}

	public class HandInput : MonoBehaviour
	{
		[SerializeField] private InputActionMap actionMap;
		[SerializeField] private InputActionProperty position;
		[SerializeField] private InputActionProperty rotation;

		[SerializeField] private InputActionProperty pointPosition;
		[SerializeField] private InputActionProperty pointRotation;
		
		[SerializeField] private InputActionProperty trackingState;

		[SerializeField] private XRRayInteractor interactor;
		private GameObject suspendedRay;
		private GameObject suspendedPoke;

		[SerializeField] private Handedness handedness;
		public Handedness Handedness => handedness;

		private static readonly Dictionary<Handedness, HandInput> hands = new();
		public static readonly ReadOnlyDictionary<Handedness, HandInput> Hands = new(hands);

		public InputActionMap Actions => actionMap;

		// Both sides stay registered on the shared rig. Only one represents the phone.
		public const Handedness PhoneHand = Handedness.Right;
		public static bool UsesHand(Handedness hand) => hand == PhoneHand || !FollowsCamera;

		/// <summary>The phone's single hand follows its camera in tracking space. Null on headsets.</summary>
		public static Transform FollowedCamera { get; private set; }

		public static void FollowCamera(Transform camera)
		{
			FollowedCamera = camera;
			foreach (HandInput hand in hands.Values)
			{
				if (hand == null) continue;
				if (hand.isActiveAndEnabled) hand.UpdateActions();
				hand.IsTrackingChanged.Invoke(hand.IsTracking);
			}
		}

		private static bool FollowsCamera => FollowedCamera != null;

		private void UpdateActions()
		{
			if (UsesHand(handedness)) actionMap.Enable();
			else actionMap.Disable();
		}

		public UnityEngine.InputSystem.InputDevice PoseDevice => FollowsCamera ? null : position.action.activeControl?.device;
		public Vector3 Position => !FollowsCamera ? position.action.ReadValue<Vector3>()
			: handedness == PhoneHand ? FollowedCamera.localPosition : Vector3.zero;
		public Quaternion Rotation => !FollowsCamera ? rotation.action.ReadValue<Quaternion>()
			: handedness == PhoneHand ? FollowedCamera.localRotation : Quaternion.identity;
		public Vector3 Forward => Rotation * Vector3.forward;
		public Vector3 PointPosition => FollowsCamera ? Position : PointsFromPeripheral
			? Position + Rotation * MountedPeripheral.Current.BarrelFromController.position
			: pointPosition.action.ReadValue<Vector3>();

		public Quaternion PointRotation => FollowsCamera ? Rotation : PointsFromPeripheral
			? Rotation * MountedPeripheral.Current.BarrelFromController.rotation
			: pointRotation.action.ReadValue<Quaternion>();

		public Vector3 PointForward => PointRotation * Vector3.forward;

		// The runtime's aim pose describes a controller held in a hand. Mounted in a cradle it
		// describes nothing, so the peripheral's barrel replaces it rather than offsetting it.
		private bool PointsFromPeripheral => MountedPeripheral.IsMountedOn(handedness);
		/// <summary>Which parts of the pose the runtime currently vouches for.</summary>
		public InputTrackingState TrackingState => !FollowsCamera
			? (InputTrackingState)trackingState.action.ReadValue<int>()
			: handedness == PhoneHand ? InputTrackingState.Position | InputTrackingState.Rotation : InputTrackingState.None;

		public bool IsTracking => TrackingState != InputTrackingState.None;

		/// <summary>A bare tracked hand, not a held controller, is driving this hand's input.</summary>
		public bool IsTrackedHand => !FollowsCamera && TrackedHandController.IsDrivingHand(
			handedness == Handedness.Left ? UnityEngine.InputSystem.CommonUsages.LeftHand : UnityEngine.InputSystem.CommonUsages.RightHand);

		/// <summary>A physical controller is tracked in either hand. Always true on a phone.</summary>
		public static bool AnyControllerTracked => FollowsCamera || TrackedHandController.IsRealControllerTracked();

		// Polled rather than latched off interactor.uiHoverEntered/Exited: the exit event is only
		// raised while the interactor keeps ticking, so a UIDocument that disappears out from under
		// the ray (menu closing, interactor disabled the same frame) can leave the latch stuck on.
		// This is the same test XRI runs internally (XRUIToolkitHandler.HasUIDocument): the world
		// space panel collider lives on the UIDocument GameObject.
		public bool InputBlocked => FollowsCamera
			? handedness != PhoneHand || ScreenSpaceUIHit.IsPrimaryTouchOverUI()
			: RayHoveredDocument != null || ScreenIsTouched;

		/// <summary>
		/// A touchscreen beside the headset carries an interface of its own: a finger on it presses that, and
		/// fires nothing in the headset.
		/// </summary>
		public static bool ScreenIsBesideHeadset { get; set; }

		private static bool ScreenIsTouched =>
			ScreenIsBesideHeadset && Touchscreen.current is { } touchscreen && touchscreen.primaryTouch.press.isPressed;

		/// <summary>The world-space UI Toolkit document under this hand's ray; null when none.</summary>
		public UIDocument RayHoveredDocument
		{
			get
			{
				if (interactor == null || !interactor.isActiveAndEnabled ||
				    !interactor.TryGetCurrent3DRaycastHit(out var hit) || hit.collider == null ||
				    !hit.collider.TryGetComponent(out UIDocument document) || !document.isActiveAndEnabled)
					return null;

				return document;
			}
		}

		public void SuspendUIPointers()
		{
			suspendedRay ??= SuspendPointer(interactor);
			suspendedPoke ??= SuspendPointer(GetComponentInChildren<XRPokeInteractor>(true));
		}

		private static GameObject SuspendPointer(XRBaseInteractor pointer)
		{
			if (pointer == null || !pointer.gameObject.activeSelf) return null;
			pointer.gameObject.SetActive(false);
			return pointer.gameObject;
		}

		public void ResumeUIPointers()
		{
			if (suspendedRay != null) suspendedRay.SetActive(true);
			if (suspendedPoke != null) suspendedPoke.SetActive(true);
			suspendedRay = null;
			suspendedPoke = null;
		}

		public static HandInput Get(Handedness h)
		{
			return hands.GetValueOrDefault(h);
		}

		public static event Action<HandInput> Registered = delegate { };
		public event Action<bool> IsTrackingChanged = delegate { };

		private static bool raysShownWithoutTarget;
		private XRInteractorLineVisual rayLine;
		private Gradient rayGradientWithoutTarget;

		/// <summary>Every hand's ray draws even when it points at nothing it can interact with.</summary>
		public static bool RaysShownWithoutTarget
		{
			get => raysShownWithoutTarget;
			set
			{
				raysShownWithoutTarget = value;
				foreach (HandInput hand in hands.Values)
					if (hand != null) hand.ApplyRayGradientWithoutTarget();
			}
		}

		private void ApplyRayGradientWithoutTarget()
		{
			if (rayLine != null)
				rayLine.invalidColorGradient = raysShownWithoutTarget ? rayLine.validColorGradient : rayGradientWithoutTarget;
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			hands.Clear();
			FollowedCamera = null;
			ScreenIsBesideHeadset = false;
			raysShownWithoutTarget = false;
			Registered = delegate { };
		}

		private void Awake()
		{
			hands[handedness] = this;

			rayLine = interactor != null ? interactor.GetComponent<XRInteractorLineVisual>() : null;
			if (rayLine != null) rayGradientWithoutTarget = rayLine.invalidColorGradient;
			ApplyRayGradientWithoutTarget();
			
			trackingState.action.performed += OnTrackingStateChanged;
		}
		
		private void OnTrackingStateChanged(InputAction.CallbackContext tracked)
		{
			if (!FollowsCamera) IsTrackingChanged.Invoke(tracked.ReadValue<int>() != 0);
		}

		private void OnDestroy()
		{
			trackingState.action.performed -= OnTrackingStateChanged;
		}

		private void OnEnable()
		{
			position.action.Enable();
			rotation.action.Enable();
			pointPosition.action.Enable();
			pointRotation.action.Enable();
			trackingState.action.Enable();
			UpdateActions();
			Registered.Invoke(this);
		}

		private void OnDisable()
		{
			position.action.Disable();
			rotation.action.Disable();
			pointPosition.action.Disable();
			pointRotation.action.Disable();
			trackingState.action.Disable();
			actionMap.Disable();
		}
	}
}
