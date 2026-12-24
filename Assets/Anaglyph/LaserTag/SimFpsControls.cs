using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Inputs.Simulation;
#if UNITY_EDITOR && ENABLE_VR
using Anaglyph.XR;
using Anaglyph.XR.Input;
using UnityEditor;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.XR.Interaction.Toolkit.Inputs.Readers;
using InputTrackingState = UnityEngine.XR.InputTrackingState;
#endif

namespace Anaglyph.LaserTag
{
	/// <summary>Locks mouse look and holds the simulated right controller in the camera's lower right.</summary>
	[DefaultExecutionOrder(XRInteractionUpdateOrder.k_InteractionSimulator + 1)]
	[RequireComponent(typeof(XRInteractionSimulator))]
	public sealed class SimFpsControls : MonoBehaviour
	{
#if UNITY_EDITOR && ENABLE_VR
		private static readonly Vector3 ControllerViewportPoint = new(0.77f, 0.2f, 0.2f);

		private readonly XRInputButtonReader held = new()
		{
			inputSourceMode = XRInputButtonReader.InputSourceMode.ManualValue,
			manualPerformed = true
		};
		private readonly XRInputButtonReader blocked = new() { inputSourceMode = XRInputButtonReader.InputSourceMode.Unused };

		private InputAction toggle;
		private XRInteractionSimulator simulator;
		private XRSimulatedHMD headset;
		private XRSimulatedController right;
		private GameObject leftInteractors;
		private bool disableLeftAfterTrackingUpdate;
		private TargetedDevices previousTargets;
		private bool leftWasTracked;
		private InputTrackingState previousLeftTracking;
		private CursorLockMode previousCursorLock;
		private bool locked;

		private void Start()
		{
			if (HandheldAR.IsActive) return;

			simulator = GetComponent<XRInteractionSimulator>();
			toggle = new InputAction(type: InputActionType.Button, binding: "<Keyboard>/backslash");
			toggle.performed += HandleToggle;
			toggle.Enable();
		}

		private void OnEnable() => toggle?.Enable();

		private void OnDisable()
		{
			toggle?.Disable();
			Unlock();
		}

		private void OnDestroy() => toggle?.Dispose();

		private void HandleToggle(InputAction.CallbackContext context)
		{
			if (locked)
			{
				Unlock();
				return;
			}

			// The editor can route keystrokes from other windows to the game.
			EditorWindow focused = EditorWindow.focusedWindow;
			if (focused && focused.GetType().Name != "GameView") return;
			if (simulator.isActiveAndEnabled) Lock();
		}

		private void OnApplicationFocus(bool focused)
		{
			if (!focused) Unlock();
		}

		private void Lock()
		{
			headset = InputSystem.GetDevice<XRSimulatedHMD>();
			right = InputSystem.GetDevice<XRSimulatedController>(CommonUsages.RightHand);
			if (headset == null || right == null) return;

			previousTargets = simulator.currentState.targetedDeviceInput;
			leftWasTracked = simulator.leftControllerIsTracked;
			previousLeftTracking = simulator.leftControllerTrackingState;
			previousCursorLock = Cursor.lockState;
			locked = true;
			Cursor.lockState = CursorLockMode.Locked;
			simulator.leftControllerIsTracked = false;
			simulator.leftControllerTrackingState = InputTrackingState.None;
			disableLeftAfterTrackingUpdate = true;
			SetTargets(TargetedDevices.FPS | TargetedDevices.RightDevice);
			SetInputOverrides();
		}

		private void Unlock()
		{
			if (!locked) return;
			locked = false;
			Cursor.lockState = previousCursorLock;
			if (leftInteractors) leftInteractors.SetActive(true);
			leftInteractors = null;
			if (!simulator) return;

			simulator.leftControllerIsTracked = leftWasTracked;
			simulator.leftControllerTrackingState = previousLeftTracking;
			SetTargets(previousTargets);
			SetInputOverrides();
		}

		// XRI 3.7 exposes the target setter only on the simulator. Its state property is read-only.
#pragma warning disable CS0618
		private void SetTargets(TargetedDevices targets) => simulator.targetedDeviceInput = targets;
#pragma warning restore CS0618

		private void SetInputOverrides()
		{
			simulator.toggleMouseInput.bypass = locked ? held : null;
			simulator.leftDeviceActionsInput.bypass = locked ? blocked : null;
			simulator.cycleDevicesInput.bypass = locked ? blocked : null;
			simulator.toggleManipulateHeadInput.bypass = locked ? blocked : null;
			simulator.toggleManipulateLeftInput.bypass = locked ? blocked : null;
			simulator.toggleManipulateRightInput.bypass = locked ? blocked : null;
		}

		private void Update()
		{
			if (!locked) return;
			Camera view = MainXRRig.Camera;
			if (Cursor.lockState != CursorLockMode.Locked || !simulator || !simulator.isActiveAndEnabled ||
			    !headset.added || !right.added || !view)
			{
				Unlock();
				return;
			}

			// HandInput must receive tracking loss before its ray, poke and collider go inactive.
			if (disableLeftAfterTrackingUpdate)
			{
				disableLeftAfterTrackingUpdate = false;
				HandInput left = HandInput.Get(Handedness.Left);
				if (left && left.gameObject.activeSelf)
				{
					leftInteractors = left.gameObject;
					leftInteractors.SetActive(false);
				}
			}

			// XRI has published this frame's headset pose before the camera transform catches up.
			Vector3 offset = view.transform.InverseTransformPoint(view.ViewportToWorldPoint(ControllerViewportPoint));
			Quaternion rotation = headset.centerEyeRotation.ReadValue();
			InputState.Change(right.devicePosition, headset.centerEyePosition.ReadValue() + rotation * offset);
			InputState.Change(right.deviceRotation, rotation);
		}
#endif
	}
}
