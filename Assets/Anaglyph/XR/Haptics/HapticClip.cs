using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

namespace Anaglyph.XR.Haptics
{
	/// <summary>A Haptics Studio effect shared by controller and phone playback.</summary>
	public sealed class HapticClip : ScriptableObject
	{
		// The arrays are passed directly to OpenXR, which measures time in nanoseconds.
		[Serializable]
		internal struct Point
		{
			public long time;
			public float value;
			public readonly float Seconds => time * 1e-9f;
		}

		[Serializable]
		internal struct Transient
		{
			public long time;
			public float amplitude;
			public float frequency;
			public readonly float Seconds => time * 1e-9f;
		}

		[SerializeField, HideInInspector] internal Point[] amplitudes;
		[SerializeField, HideInInspector] internal Point[] frequencies;
		[SerializeField, HideInInspector] internal Transient[] transients;
		[SerializeField, HideInInspector] internal float impulseAmplitude;
		[SerializeField, HideInInspector] internal float impulseDuration;

		private readonly List<InputDevice> devices = new();
		private PhoneHapticClip phone;
		public float DurationSeconds => amplitudes[^1].Seconds;

		public void PlayOnPhone()
		{
			phone ??= new PhoneHapticClip(this);
			phone.Play();
		}

		public void PlayOnController(XRNode hand)
		{
			// A hand can have separate tracking and controller devices.
			devices.Clear();
			InputDevices.GetDevicesAtXRNode(hand, devices);
			foreach (InputDevice device in devices)
			{
				if (!device.isValid) continue;
				if (ParametricHapticsFeature.TryPlay(this, device, hand)) return;
				if (impulseAmplitude > 0 && device.TryGetHapticCapabilities(out HapticCapabilities capabilities) &&
				    capabilities.supportsImpulse && device.SendHapticImpulse(0, impulseAmplitude, impulseDuration))
					return;
			}
		}
	}
}
