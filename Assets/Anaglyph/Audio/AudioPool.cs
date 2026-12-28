using System;
using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.Audio
{
	/// <summary>Reuses spatial audio sources for direct sounds and their reflections.</summary>
	public sealed class AudioPool : MonoBehaviour
	{
		public static AudioPool Instance { get; private set; }

		[SerializeField] private AudioSource voicePrefab;
		private const int InitSourceCount = 10;
		private const float ClearCutoffHz = 22000f;
		private const float MuffledCutoffHz = 800f;

		// echoes lose to direct sounds when Unity runs out of real voices
		private const int DirectPriority = 128;
		private const int ReflectionPriority = 200;
		private const int MaxReflectionVoices = 8;

		private readonly List<AudioSource> allSources = new();
		private readonly List<AudioLowPassFilter> allFilters = new();
		private readonly List<SoundReflection> reflections = new();

		/// <summary>Adjusts the position, volume and tone of direct sounds. Null = none.</summary>
		public static ISoundRouting Routing { get; set; }

		/// <summary>Adds echoes of pooled sounds. Null = none.</summary>
		public static ISoundReflections Reflections { get; set; }

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			Instance = null;
			Routing = null;
			Reflections = null;
		}

		private void Awake()
		{
			Instance = this;
			for (int i = 0; i < InitSourceCount; i++) InstantiateNewSource();
		}

		private void OnDestroy()
		{
			if (Instance == this) Instance = null;
		}

		private void InstantiateNewSource()
		{
			AudioSource source = Instantiate(voicePrefab, transform);
			allSources.Add(source);
			allFilters.Add(source.GetComponent<AudioLowPassFilter>());
		}

		/// <param name="fullVolumeDistance">Distance the sound keeps full volume to; beyond it, volume halves per doubling of distance.</param>
		public static void Play(AudioClip clip, Vector3 pos, float vol = 1, float fullVolumeDistance = 1)
		{
			if (clip != null) Instance.PlaySound(clip, pos, vol, fullVolumeDistance);
		}

		private void PlaySound(AudioClip clip, Vector3 pos, float vol, float fullVolumeDistance)
		{
			if (Routing == null || !Routing.TryRoute(pos, out SoundRoute direct))
				direct = new SoundRoute { apparentSource = pos, gain = 1 };
			PlayVoice(clip, direct.apparentSource, vol * direct.gain, fullVolumeDistance, direct.muffle, 0, false);

			if (Reflections == null) return;
			int available = MaxReflectionVoices - ReflectionVoicesInUse();
			if (available <= 0) return;

			reflections.Clear();
			Reflections.FindReflections(pos, reflections);
			int count = Math.Min(available, reflections.Count);
			for (int i = 0; i < count; i++)
			{
				SoundReflection reflection = reflections[i];
				PlayVoice(clip, reflection.apparentSource, vol * reflection.gain, fullVolumeDistance, reflection.muffle,
					reflection.delaySeconds, true);
			}
		}

		private async void PlayVoice(AudioClip clip, Vector3 pos, float vol, float fullVolumeDistance, float muffle,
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

				await Awaitable.WaitForSecondsAsync(delaySeconds + clip.length, destroyCancellationToken);
			}
			catch (OperationCanceledException)
			{
			}
			finally
			{
				if (player != null) player.gameObject.SetActive(false);
			}
		}

		private int ReflectionVoicesInUse()
		{
			int inUse = 0;
			foreach (AudioSource source in allSources)
				if (source.gameObject.activeSelf && source.priority == ReflectionPriority)
					inUse++;
			return inUse;
		}
	}
}
