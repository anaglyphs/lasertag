using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.NativeTypes;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.XR.OpenXR.Features;
#endif

namespace Anaglyph.XR.Haptics
{
	/// <summary>Plays a complete effect on Unity's OpenXR vibration action for one hand.</summary>
#if UNITY_EDITOR
	[OpenXRFeature(UiName = "Parametric Haptics",
		BuildTargetGroups = new[] { BuildTargetGroup.Android, BuildTargetGroup.Standalone },
		Company = "Anaglyph",
		Desc = "Plays controller haptics with amplitude, frequency and transient curves.",
		Category = FeatureCategory.Feature,
		FeatureId = "com.anaglyph.xr.parametric-haptics",
		OpenxrExtensionStrings = Extension,
		Version = "1.0.0")]
#endif
	public sealed unsafe class ParametricHapticsFeature : OpenXRFeature
	{
		private const string Extension = "XR_EXT_haptic_parametric";
		private const int MaxPointsPerFrame = 500;

		private static ParametricHapticsFeature active;
		private ulong instance;
		private ulong session;
		private ulong leftHand;
		private ulong rightHand;
		private GetSystemProperties getSystemProperties;
		private ApplyHapticFeedback applyHapticFeedback;
		private bool supported;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => active = null;

		protected override bool OnInstanceCreate(ulong xrInstance)
		{
			if (!OpenXRRuntime.IsExtensionEnabled(Extension)) return true;

			instance = xrInstance;
			GetInstanceProcAddr getProc = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddr>(xrGetInstanceProcAddr);
			if (getProc(instance, "xrGetSystemProperties", out IntPtr properties) == XrResult.Success &&
			    getProc(instance, "xrApplyHapticFeedback", out IntPtr apply) == XrResult.Success &&
			    properties != IntPtr.Zero && apply != IntPtr.Zero)
			{
				getSystemProperties = Marshal.GetDelegateForFunctionPointer<GetSystemProperties>(properties);
				applyHapticFeedback = Marshal.GetDelegateForFunctionPointer<ApplyHapticFeedback>(apply);
			}
			return true;
		}

		protected override void OnSystemChange(ulong xrSystem)
		{
			XrSystemHapticParametricPropertiesEXT haptics = new() { type = XrStructureType.SystemHapticParametricPropertiesEXT };
			XrSystemProperties properties = new() { type = XrStructureType.SystemProperties, next = &haptics };
			supported = getSystemProperties != null && xrSystem != 0 &&
			            getSystemProperties(instance, xrSystem, ref properties) == XrResult.Success &&
			            haptics.supportsParametricHaptics != 0;
		}

		protected override void OnSessionBegin(ulong xrSession)
		{
			if (!supported) return;
			session = xrSession;
			leftHand = StringToPath("/user/hand/left");
			rightHand = StringToPath("/user/hand/right");
			active = this;
		}

		protected override void OnSessionEnd(ulong xrSession) => ClearSession();
		protected override void OnSessionDestroy(ulong xrSession) => ClearSession();

		private void ClearSession()
		{
			if (active == this) active = null;
			session = 0;
		}

		protected override void OnInstanceDestroy(ulong xrInstance)
		{
			ClearSession();
			instance = 0;
			supported = false;
			getSystemProperties = null;
			applyHapticFeedback = null;
		}

		internal static bool TryPlay(HapticClip clip, InputDevice device, XRNode hand)
		{
			if (active == null || clip.amplitudes.Length < 2 || clip.amplitudes.Length > MaxPointsPerFrame ||
			    clip.frequencies.Length > MaxPointsPerFrame || clip.transients.Length > MaxPointsPerFrame)
				return false;

			XrHapticActionInfo action = new()
			{
				type = XrStructureType.HapticActionInfo,
				action = active.GetAction(device, "Haptic"),
				subactionPath = hand == XRNode.LeftHand ? active.leftHand : active.rightHand
			};
			if (action.action == 0 || action.subactionPath == 0) return false;

			fixed (HapticClip.Point* amplitudes = clip.amplitudes)
			fixed (HapticClip.Point* frequencies = clip.frequencies)
			fixed (HapticClip.Transient* transients = clip.transients)
			{
				XrHapticParametricVibrationEXT vibration = new()
				{
					type = XrStructureType.HapticParametricVibrationEXT,
					amplitudePointCount = (uint)clip.amplitudes.Length,
					amplitudePoints = amplitudes,
					frequencyPointCount = (uint)clip.frequencies.Length,
					frequencyPoints = frequencies,
					transientCount = (uint)clip.transients.Length,
					transients = transients
				};
				return active.applyHapticFeedback(active.session, ref action, ref vibration) == XrResult.Success;
			}
		}

		private delegate XrResult GetInstanceProcAddr(ulong instance, [MarshalAs(UnmanagedType.LPStr)] string name, out IntPtr function);
		private delegate XrResult GetSystemProperties(ulong instance, ulong system, ref XrSystemProperties properties);
		private delegate XrResult ApplyHapticFeedback(ulong session, ref XrHapticActionInfo action, ref XrHapticParametricVibrationEXT vibration);

		private struct XrSystemProperties
		{
			public XrStructureType type;
			public void* next;
			public ulong systemId;
			public uint vendorId;
			public fixed byte systemName[256];
			public fixed uint graphicsProperties[3];
			public fixed uint trackingProperties[2];
		}

		private struct XrSystemHapticParametricPropertiesEXT
		{
			public XrStructureType type;
			public void* next;
			public uint supportsParametricHaptics;
		}

		private struct XrHapticActionInfo
		{
			public XrStructureType type;
			public void* next;
			public ulong action;
			public ulong subactionPath;
		}

		private struct XrHapticParametricVibrationEXT
		{
			public XrStructureType type;
			public void* next;
			public uint amplitudePointCount;
			public HapticClip.Point* amplitudePoints;
			public uint frequencyPointCount;
			public HapticClip.Point* frequencyPoints;
			public uint transientCount;
			public HapticClip.Transient* transients;
			public float minFrequencyHz;
			public float maxFrequencyHz;
			public int streamFrameType;
		}
	}
}
