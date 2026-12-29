using System.Runtime.InteropServices;
using Anaglyph.XR.Input;
using StrikerLink.Shared.Client;
using StrikerLink.Shared.Devices.DeviceFeatures;
using StrikerLink.Shared.Devices.Types;
using StrikerLink.Unity.Runtime.Core;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Utilities;

namespace Anaglyph.StrikerSupport
{
	/// <summary>Reports the mounted Mavrik and its trigger while both the service and gun are connected.</summary>
	public class StrikerInputDevice : MonoBehaviour
	{
		[SerializeField] private HandPeripheral peripheral;

		private MavrikDevice inputDevice;

		private StrikerController controller;
		private bool waitForRelease;

		private void Awake() => inputDevice = InputSystem.AddDevice<MavrikDevice>();

		private void Start()
		{
			controller = StrikerController.Controller;
			InputSystem.onBeforeUpdate += HandleInputUpdate;
		}

		private void OnEnable()
		{
			if (didStart) InputSystem.onBeforeUpdate += HandleInputUpdate;
		}

		private void OnDisable()
		{
			InputSystem.onBeforeUpdate -= HandleInputUpdate;
			if (!didStart) return;
			waitForRelease |= inputDevice.trigger.isPressed;
			InputSystem.ResetDevice(inputDevice);
			MountedPeripheral.Set(null);
		}

		private void OnDestroy() => InputSystem.RemoveDevice(inputDevice);

		private void HandleInputUpdate()
		{
			StrikerClient client = controller.GetClient();
			// Device state persists in the SDK across a service disconnect.
			DeviceBase device = client != null && client.IsConnected ? client.GetDevice(0) : null;
			bool mounted = device != null && device.Connected;
			MountedPeripheral.Set(mounted ? peripheral : null);

			float triggerAxis = mounted ? device.GetAxis(DeviceAxis.TriggerAxis) : 0;
			if (!mounted) waitForRelease |= inputDevice.trigger.isPressed;
			else if (triggerAxis <= inputDevice.trigger.pressPointOrDefault * InputSystem.settings.buttonReleaseThreshold)
				waitForRelease = false;
			if (waitForRelease) triggerAxis = 0;
			if (triggerAxis != inputDevice.trigger.value)
				inputDevice.trigger.QueueValueChange(triggerAxis);
		}
	}



	[StructLayout(LayoutKind.Explicit, Size = 32)]
	public struct MavrikState : IInputStateTypeInfo
	{
		public FourCC format => new FourCC('M', 'V', 'R', 'K');

		[FieldOffset(5)] 
		[InputControl(layout = "Button")]
		public ushort trigger;
	}

#if UNITY_EDITOR
	[InitializeOnLoad]
#endif
	[InputControlLayout(displayName = "StrikerVR Mavrik", stateType = typeof(MavrikState))]
	public class MavrikDevice : InputDevice
	{
		static MavrikDevice()
		{
			InputSystem.RegisterLayout<MavrikDevice>();
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void InitializeInPlayer() { }

		public ButtonControl trigger { get; private set; }


		protected override void FinishSetup()
		{
			base.FinishSetup();
			trigger = GetChildControl<ButtonControl>(nameof(MavrikState.trigger));
		}
	}
}
