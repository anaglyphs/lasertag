using System;
using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.Audio
{
	[DefaultExecutionOrder(-50)]
	public static class AudioPool
	{
		private const int InitSourceCount = 10;
		private const float ClearCutoffHz = 22000f;
		private const float MuffledCutoffHz = 800f;

		// echoes lose to direct sounds when Unity runs out of real voices
		private const int DirectPriority = 128;
		private const int ReflectionPriority = 200;
		private const int MaxReflectionVoices = 8;

		private static readonly List<AudioSource> allSources = new();
		private static readonly List<AudioLowPassFilter> allFilters = new();
		private static readonly List<SoundReflection> reflections = new();

		/// <summary>Moves and muffles pooled sounds that something stands in the way of. Null = none.</summary>
		public static ISoundRouting Routing { get; set; }

		/// <summary>Adds echoes of pooled sounds. Null = none.</summary>
		public static ISoundReflections Reflections { get; set; }

		[RuntimeInitializeOnLoadMethod]
		private static void Init()
		{
			allSources.Clear();
			allFilters.Clear();
			for (int i = 0; i < InitSourceCount; i++) InstantiateNewSource();
		}

		private static void InstantiateNewSource()
		{
			GameObject sourceObj = new($"Audiosource {allSources.Count}");
			AudioSource source = sourceObj.AddComponent<AudioSource>();
			source.playOnAwake = false;
			source.spatialBlend = 1.0f;
			source.dopplerLevel = 0.0f;
			source.gameObject.SetActive(false);
			allSources.Add(source);
			allFilters.Add(sourceObj.AddComponent<AudioLowPassFilter>());
		}

		/// <param name="fullVolumeDistance">Distance the sound keeps full volume to; beyond it, volume halves per doubling of distance.</param>
		public static void Play(AudioClip clip, Vector3 pos, float vol = 1, float fullVolumeDistance = 1)
		{
			if (clip == null) return;

			Vector3 heardFrom = pos;
			float muffle = 0;
			if (Routing != null && Routing.TryRoute(pos, out Vector3 apparentSource, out float routedMuffle))
			{
				heardFrom = apparentSource;
				muffle = routedMuffle;
			}

			PlayVoice(clip, heardFrom, vol, fullVolumeDistance, muffle, 0, false);

			if (Reflections == null) return;

			reflections.Clear();
			Reflections.FindReflections(pos, reflections);
			foreach (SoundReflection reflection in reflections)
			{
				if (ReflectionVoicesInUse() >= MaxReflectionVoices) break;
				PlayVoice(clip, reflection.apparentSource, vol * reflection.gain, fullVolumeDistance, reflection.muffle,
					reflection.delaySeconds, true);
			}
		}

		private static async void PlayVoice(AudioClip clip, Vector3 pos, float vol, float fullVolumeDistance, float muffle,
			float delaySeconds,
			bool isReflection)
		{
			// A source stays taken until its timer below ends, even once it has gone quiet:
			// handing it out sooner would let that timer cut off the next sound.
			int slot = allSources.FindIndex(source => !source.gameObject.activeSelf);
			if (slot < 0)
			{
				InstantiateNewSource();
				slot = allSources.Count - 1;
			}

			AudioSource player = allSources[slot];
			allFilters[slot].cutoffFrequency =
				ClearCutoffHz * Mathf.Pow(MuffledCutoffHz / ClearCutoffHz, Mathf.Clamp01(muffle));

			player.gameObject.SetActive(true);

			try
			{
				player.transform.position = pos;
				player.priority = isReflection ? ReflectionPriority : DirectPriority;
				player.clip = clip;
				player.volume = vol;
				player.minDistance = fullVolumeDistance;
				player.PlayDelayed(delaySeconds);

				await Awaitable.WaitForSecondsAsync(delaySeconds + clip.length);
			}
			catch (OperationCanceledException)
			{
			}
			finally
			{
				if (player != null) player.gameObject.SetActive(false);
			}
		}

		private static int ReflectionVoicesInUse()
		{
			int inUse = 0;
			foreach (AudioSource source in allSources)
				if (source.gameObject.activeSelf && source.priority == ReflectionPriority)
					inUse++;
			return inUse;
		}
	}
}
