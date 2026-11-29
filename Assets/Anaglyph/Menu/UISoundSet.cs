using System;
using System.Collections.Generic;
using UnityEngine;
using Random = UnityEngine.Random;

namespace Anaglyph.Menu
{
	/// <summary>Clips by the names stylesheets give in sound properties such as <c>--click-sound</c>.</summary>
	[CreateAssetMenu(menuName = "Anaglyph/UI Sound Set")]
	public class UISoundSet : ScriptableObject
	{
		[Serializable]
		private struct NamedSound
		{
			public string name;
			public AudioClip[] clips;
		}

		[SerializeField] private NamedSound[] sounds = Array.Empty<NamedSound>();

		private readonly HashSet<string> reportedUnknownNames = new();
		private readonly Dictionary<string, int> lastPickedIndexByName = new();

		public bool HasClips(string soundName)
		{
			foreach (NamedSound sound in sounds)
				if (sound.name == soundName) return sound.clips is { Length: > 0 };
			return false;
		}

		/// <summary>A random clip of the name, never the one it picked last time. Null for "none", or a name with no clips.</summary>
		public AudioClip Find(string soundName)
		{
			if (string.IsNullOrEmpty(soundName) || soundName == "none") return null;
			foreach (NamedSound sound in sounds)
				if (sound.name == soundName) return PickRandomClipOtherThanLast(sound);
			if (reportedUnknownNames.Add(soundName))
				Debug.LogWarning($"{name} has no sound named '{soundName}'.", this);
			return null;
		}

		private AudioClip PickRandomClipOtherThanLast(NamedSound sound)
		{
			int count = sound.clips?.Length ?? 0;
			if (count == 0) return null;
			int index = Random.Range(0, count);
			if (count > 1 && lastPickedIndexByName.TryGetValue(sound.name, out int last) && index == last)
				index = (index + Random.Range(1, count)) % count;
			lastPickedIndexByName[sound.name] = index;
			return sound.clips[index];
		}
	}
}
