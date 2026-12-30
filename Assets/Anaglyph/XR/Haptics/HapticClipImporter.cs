#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Anaglyph.XR.Haptics
{
	/// <summary>Converts Haptics Studio envelopes and emphasis points into playback data at import time.</summary>
	[ScriptedImporter(4, "haptic", AllowCaching = true)]
	public sealed class HapticClipImporter : ScriptedImporter
	{
		public override void OnImportAsset(AssetImportContext context)
		{
			StudioClip source = JsonUtility.FromJson<StudioClip>(File.ReadAllText(context.assetPath));
			StudioEnvelopes envelopes = source?.signals?.continuous?.envelopes;
			if (envelopes?.amplitude == null || envelopes.amplitude.Length == 0)
				throw new InvalidDataException("Missing haptic amplitude envelope.");

			List<HapticClip.Point> amplitudes = new();
			List<HapticClip.Point> frequencies = new();
			List<HapticClip.Transient> transients = new();
			foreach (StudioAmplitudePoint point in envelopes.amplitude)
			{
				AddPoint(amplitudes, point.time, point.amplitude);
				if (point.emphasis == null || point.emphasis.amplitude <= 0) continue;
				transients.Add(new HapticClip.Transient
				{
					time = amplitudes[^1].time,
					amplitude = Mathf.Clamp01(point.emphasis.amplitude),
					frequency = Mathf.Clamp01(point.emphasis.frequency)
				});
			}

			foreach (StudioFrequencyPoint point in envelopes.frequency ?? Array.Empty<StudioFrequencyPoint>())
				AddPoint(frequencies, point.time, point.frequency);

			if (frequencies.Count > 0 && frequencies[^1].time > amplitudes[^1].time)
				amplitudes.Add(new HapticClip.Point { time = frequencies[^1].time, value = amplitudes[^1].value });

			HapticClip clip = ScriptableObject.CreateInstance<HapticClip>();
			clip.name = Path.GetFileNameWithoutExtension(context.assetPath);
			clip.amplitudes = amplitudes.ToArray();
			clip.frequencies = frequencies.ToArray();
			clip.transients = transients.ToArray();
			SetFallbackImpulse(clip);

			// Unity derives the file ID referenced by weapon prefabs from this identifier and asset type.
			context.AddObjectToAsset("com.meta.xr.sdk.HapticClip", clip);
			context.SetMainObject(clip);
		}

		// A single pulse at peak strength with the same area avoids buzzing through a quiet tail.
		private static void SetFallbackImpulse(HapticClip clip)
		{
			float area = 0;
			float peak = clip.amplitudes[0].value;
			for (int i = 1; i < clip.amplitudes.Length; i++)
			{
				HapticClip.Point previous = clip.amplitudes[i - 1];
				HapticClip.Point current = clip.amplitudes[i];
				area += (current.Seconds - previous.Seconds) * (previous.value + current.value) * 0.5f;
				peak = Mathf.Max(peak, current.value);
			}

			foreach (HapticClip.Transient transient in clip.transients)
				peak = Mathf.Max(peak, transient.amplitude);

			clip.impulseAmplitude = peak;
			clip.impulseDuration = peak > 0 ? Mathf.Max(0.01f, area / peak) : 0;
		}

		private static void AddPoint(List<HapticClip.Point> points, float seconds, float value)
		{
			long time = (long)Math.Round(seconds * 1e9);
			if (time < 0 || (points.Count > 0 && time < points[^1].time))
				throw new InvalidDataException("Haptic times must be nonnegative and in order.");

			if (points.Count == 0 && time > 0)
				points.Add(new HapticClip.Point { time = 0, value = value });
			points.Add(new HapticClip.Point { time = time, value = Mathf.Clamp01(value) });
		}

		[Serializable] private class StudioClip { public StudioSignals signals; }
		[Serializable] private class StudioSignals { public StudioContinuous continuous; }
		[Serializable] private class StudioContinuous { public StudioEnvelopes envelopes; }

		[Serializable]
		private class StudioEnvelopes
		{
			public StudioAmplitudePoint[] amplitude;
			public StudioFrequencyPoint[] frequency;
		}

		[Serializable]
		private class StudioAmplitudePoint
		{
			public float time;
			public float amplitude;
			public StudioEmphasis emphasis;
		}

		[Serializable]
		private class StudioEmphasis
		{
			public float amplitude;
			public float frequency;
		}

		[Serializable]
		private class StudioFrequencyPoint
		{
			public float time;
			public float frequency;
		}
	}
}
#endif
