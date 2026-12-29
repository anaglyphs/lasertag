using System;
using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.Audio
{
	public enum SoundPriority { Important = 80, Normal = 128, Repeated = 160 }

	/// <summary>Reuses spatial audio sources for direct sounds and their reflections.</summary>
	public sealed class AudioPool : MonoBehaviour
	{
		public static AudioPool Instance { get; private set; }

		[SerializeField] private AudioSource voicePrefab;
		private const int InitSourceCount = 10;
		private const float ClearCutoffHz = 22000f;
		private const float MuffledCutoffHz = 800f;
		private const int ReflectionPriority = 200;
		private const int MaxReflectionVoices = 8;

		/// <summary>One independently positioned, filtered sound on the audio clock.</summary>
		private sealed class Voice
		{
			public readonly AudioSource source;
			public readonly AudioLowPassFilter filter;
			public int priority;
			public double starts, ends;

			public Voice(AudioSource source)
			{
				this.source = source;
				filter = source.GetComponent<AudioLowPassFilter>();
			}
		}

		private readonly Stack<Voice> free = new();
		private readonly List<Voice> playing = new();
		private readonly List<SoundReflection> reflections = new();
		private int reflectionVoices;
		private int realVoices;
		private int maxVoices;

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
			AudioConfiguration audio = AudioSettings.GetConfiguration();
			realVoices = audio.numRealVoices;
			maxVoices = audio.numVirtualVoices;
			for (int i = 0; i < InitSourceCount; i++) free.Push(CreateVoice());
		}

		private Voice CreateVoice() => new(Instantiate(voicePrefab, transform));

		private void OnDestroy()
		{
			if (Instance == this) Instance = null;
		}

		private void OnDisable()
		{
			for (int i = playing.Count - 1; i >= 0; i--) Release(i);
		}

		private void Update()
		{
			if (playing.Count == 0) return;
			double now = AudioSettings.dspTime;
			for (int i = playing.Count - 1; i >= 0; i--)
				if (playing[i].ends <= now && !playing[i].source.isPlaying) Release(i);
		}

		private void Release(int index)
		{
			Voice voice = playing[index];
			playing.RemoveAt(index);
			if (voice.priority == ReflectionPriority) reflectionVoices--;
			voice.source.gameObject.SetActive(false);
			voice.source.clip = null;
			free.Push(voice);
		}

		/// <param name="fullVolumeDistance">Distance the sound keeps full volume to. Beyond it, volume halves per doubling of distance.</param>
		public static void Play(AudioClip clip, Vector3 pos, float vol = 1, float fullVolumeDistance = 1,
			SoundPriority priority = SoundPriority.Normal)
		{
			if (clip != null) Instance.PlaySound(clip, pos, vol, fullVolumeDistance, priority);
		}

		private void PlaySound(AudioClip clip, Vector3 pos, float vol, float fullVolumeDistance, SoundPriority priority)
		{
			if (Routing == null || !Routing.TryRoute(pos, out SoundRoute direct))
				direct = new SoundRoute { apparentSource = pos, gain = 1 };
			PlayVoice(clip, direct.apparentSource, vol * direct.gain, fullVolumeDistance, direct.muffle, 0, (int)priority);

			if (Reflections == null) return;
			int available = Math.Min(MaxReflectionVoices - reflectionVoices, realVoices - playing.Count);
			if (available <= 0) return;

			reflections.Clear();
			Reflections.FindReflections(pos, reflections);
			int count = Math.Min(available, reflections.Count);
			for (int i = 0; i < count; i++)
			{
				SoundReflection reflection = reflections[i];
				PlayVoice(clip, reflection.apparentSource, vol * reflection.gain, fullVolumeDistance, reflection.muffle,
					reflection.delaySeconds, ReflectionPriority);
			}
		}

		private void PlayVoice(AudioClip clip, Vector3 pos, float vol, float fullVolumeDistance, float muffle,
			float delaySeconds, int priority)
		{
			double now = AudioSettings.dspTime;
			if (free.Count == 0 && playing.Count >= realVoices) ReclaimVirtualVoice(now);
			if (playing.Count >= maxVoices) return;

			Voice voice = free.Count > 0 ? free.Pop() : CreateVoice();
			voice.priority = priority;
			voice.starts = now + delaySeconds;
			voice.ends = voice.starts + clip.length;
			playing.Add(voice);
			if (priority == ReflectionPriority) reflectionVoices++;

			voice.filter.cutoffFrequency = ClearCutoffHz * Mathf.Pow(MuffledCutoffHz / ClearCutoffHz, Mathf.Clamp01(muffle));
			AudioSource player = voice.source;
			player.transform.position = pos;
			player.priority = priority;
			player.clip = clip;
			player.volume = vol;
			player.minDistance = fullVolumeDistance;
			player.gameObject.SetActive(true);
			player.PlayDelayed(delaySeconds);
		}

		// Only recycle sounds already culled by Unity. Prefer an echo over a repeated effect.
		private void ReclaimVirtualVoice(double now)
		{
			int repeated = -1;
			for (int i = 0; i < playing.Count; i++)
			{
				Voice voice = playing[i];
				if (voice.starts >= now || voice.priority < (int)SoundPriority.Repeated) continue;
				if (voice.priority == ReflectionPriority)
				{
					if (!voice.source.isVirtual) continue;
					Release(i);
					return;
				}
				if (repeated < 0 && voice.source.isVirtual) repeated = i;
			}
			if (repeated >= 0) Release(repeated);
		}
	}
}
