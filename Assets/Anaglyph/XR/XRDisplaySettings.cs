using UnityEngine;
using UnityEngine.XR.OpenXR.Features.Extensions.PerformanceSettings;
#if UNITY_ANDROID && !UNITY_EDITOR
using Unity.Collections;
using UnityEngine.XR;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR.Features.Meta;
#endif

namespace Anaglyph.XR
{
	/// <summary>
	/// Applies headset display and performance settings once XR is running: one set while <see cref="Busy"/>,
	/// a gentler one otherwise to save battery. Does nothing outside Android player builds.
	/// </summary>
	public class XRDisplaySettings : MonoBehaviour
	{
		[System.Serializable]
		private struct Level
		{
			[Tooltip("Snaps to the nearest refresh rate the headset supports")]
			public float refreshRate;

			[Tooltip("Requires the Performance Settings OpenXR feature")]
			public PerformanceLevelHint cpu;

			[Tooltip("Requires the Performance Settings OpenXR feature")]
			public PerformanceLevelHint gpu;
		}

		[SerializeField] private Level busy = new()
		{
			refreshRate = 90f, cpu = PerformanceLevelHint.SustainedHigh, gpu = PerformanceLevelHint.SustainedHigh,
		};

		[SerializeField] private Level idle = new()
		{
			refreshRate = 72f, cpu = PerformanceLevelHint.SustainedLow, gpu = PerformanceLevelHint.SustainedLow,
		};

		[Tooltip("0 = off, 1 = maximum. Requires Unity's Foveated Rendering OpenXR feature")]
		[Range(0f, 1f)]
		[SerializeField] private float foveationLevel = 0f;

		/// <summary>Whether the app needs the busy settings, such as while in a session.</summary>
		public static bool Busy { get; set; }

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void Init() => Busy = false;

#if UNITY_ANDROID && !UNITY_EDITOR
		private bool applied;
		private bool appliedBusy;

		private void Update()
		{
			if (applied && appliedBusy == Busy)
				return;

			var display = XRGeneralSettings.Instance?.Manager?.activeLoader?.GetLoadedSubsystem<XRDisplaySubsystem>();
			if (display == null || !display.running)
				return;

			appliedBusy = Busy;
			Level level = appliedBusy ? busy : idle;
			RequestNearestSupportedRefreshRate(display, level.refreshRate);
			display.foveatedRenderingLevel = foveationLevel;
			RequestPerformanceLevel(PerformanceDomain.Cpu, level.cpu);
			RequestPerformanceLevel(PerformanceDomain.Gpu, level.gpu);
			applied = true;
		}

		private void OnValidate() => applied = false;

		private void OnApplicationPause(bool paused)
		{
			if (!paused)
				applied = false;
		}

		private static void RequestNearestSupportedRefreshRate(XRDisplaySubsystem display, float targetRefreshRate)
		{
			if (!display.TryGetSupportedDisplayRefreshRates(Allocator.Temp, out var supportedRates))
				return;
			if (supportedRates.Length == 0)
				return;

			float nearestRate = supportedRates[0];
			foreach (float rate in supportedRates)
				if (Mathf.Abs(rate - targetRefreshRate) < Mathf.Abs(nearestRate - targetRefreshRate))
					nearestRate = rate;
			supportedRates.Dispose();

			if (!display.TryRequestDisplayRefreshRate(nearestRate))
				Debug.LogWarning($"[{nameof(XRDisplaySettings)}] Request for {nearestRate} Hz failed");
		}

		private static void RequestPerformanceLevel(PerformanceDomain domain, PerformanceLevelHint level)
		{
			if (!XrPerformanceSettingsFeature.SetPerformanceLevelHint(domain, level))
				Debug.LogWarning($"[{nameof(XRDisplaySettings)}] Request for {domain} {level} failed");
		}
#endif
	}
}
