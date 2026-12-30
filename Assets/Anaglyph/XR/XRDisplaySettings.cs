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
	/// Reduces headset refresh rate under sustained load and saves power when idle.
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
		private const float FallbackRefreshRate = 72f;
		private const float MinimumFrameRateFraction = 0.95f;
		private const int SlowSamplesBeforeDrop = 3;
		private const int StableSamplesBeforeRetry = 30;

		private XRDisplaySubsystem display;
		private bool appliedBusy;
		private float preferredRate;
		private bool canReduceRate;
		private bool reduced;
		private float sampleSeconds;
		private int sampleFrames;
		private int consecutiveSamples;

		private void Update()
		{
			if (display != null && appliedBusy == Busy)
			{
				if (canReduceRate && AppFocus.IsFocused)
					MeasureFrameRate();
				return;
			}

			XRDisplaySubsystem activeDisplay = XRGeneralSettings.Instance?.Manager?.activeLoader?.GetLoadedSubsystem<XRDisplaySubsystem>();
			if (activeDisplay == null || !activeDisplay.running)
				return;

			display = activeDisplay;
			appliedBusy = Busy;
			Level level = appliedBusy ? busy : idle;
			ConfigureRefreshRate(level.refreshRate);
			display.foveatedRenderingLevel = foveationLevel;
			RequestPerformanceLevel(PerformanceDomain.Cpu, level.cpu);
			RequestPerformanceLevel(PerformanceDomain.Gpu, level.gpu);
		}

		private void OnValidate() => display = null;

		private void OnDisable() => display = null;

		private void OnApplicationPause(bool paused)
		{
			if (!paused)
				display = null;
		}

		private void OnApplicationFocus(bool focused) => ResetSamples();

		private void ResetSamples()
		{
			sampleSeconds = 0f;
			sampleFrames = 0;
			consecutiveSamples = 0;
		}

		private void MeasureFrameRate()
		{
			sampleSeconds += Time.unscaledDeltaTime;
			sampleFrames++;
			if (sampleSeconds < 1f)
				return;

			float framesPerSecond = sampleFrames / sampleSeconds;
			sampleSeconds = 0f;
			sampleFrames = 0;
			if (!display.running)
			{
				display = null;
				return;
			}

			float targetRate = reduced ? FallbackRefreshRate : preferredRate;
			float minimumFps = targetRate * MinimumFrameRateFraction;
			bool shouldSwitch = reduced ? framesPerSecond >= minimumFps : framesPerSecond < minimumFps;
			consecutiveSamples = shouldSwitch ? consecutiveSamples + 1 : 0;
			int requiredSamples = reduced ? StableSamplesBeforeRetry : SlowSamplesBeforeDrop;
			if (consecutiveSamples < requiredSamples)
				return;

			consecutiveSamples = 0;
			// The runtime can independently lower the refresh rate for thermal reasons.
			if (display.TryGetDisplayRefreshRate(out float actualRate) && actualRate < targetRate - 1f)
				return;

			if (RequestRefreshRate(reduced ? preferredRate : FallbackRefreshRate))
				reduced = !reduced;
		}

		private void ConfigureRefreshRate(float targetRefreshRate)
		{
			ResetSamples();
			reduced = false;
			canReduceRate = false;
			if (!display.TryGetSupportedDisplayRefreshRates(Allocator.Temp, out NativeArray<float> supportedRates))
				return;

			using (supportedRates)
			{
				if (supportedRates.Length == 0)
					return;

				bool supportsFallback = false;
				preferredRate = supportedRates[0];
				foreach (float rate in supportedRates)
				{
					if (rate == FallbackRefreshRate)
						supportsFallback = true;
					if (Mathf.Abs(rate - targetRefreshRate) < Mathf.Abs(preferredRate - targetRefreshRate))
						preferredRate = rate;
				}

				if (RequestRefreshRate(preferredRate))
					canReduceRate = appliedBusy && supportsFallback && preferredRate > FallbackRefreshRate;
			}
		}

		private bool RequestRefreshRate(float rate)
		{
			if (display.TryRequestDisplayRefreshRate(rate))
				return true;

			Debug.LogWarning($"[{nameof(XRDisplaySettings)}] Request for {rate} Hz failed");
			return false;
		}

		private static void RequestPerformanceLevel(PerformanceDomain domain, PerformanceLevelHint level)
		{
			if (!XrPerformanceSettingsFeature.SetPerformanceLevelHint(domain, level))
				Debug.LogWarning($"[{nameof(XRDisplaySettings)}] Request for {domain} {level} failed");
		}
#endif
	}
}
