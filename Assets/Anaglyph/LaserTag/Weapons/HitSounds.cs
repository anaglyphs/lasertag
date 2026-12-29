using Anaglyph.LaserTag.Weapons.Bullets;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons
{
	/// <summary>Plays shooter-only hit and kill confirmations with the local marker.</summary>
	[RequireComponent(typeof(AudioSource))]
	public class HitSounds : MonoBehaviour
	{
		[SerializeField] private AudioClip[] hitClips;
		[SerializeField] private AudioClip killClip;
		[SerializeField] private float pitchAtFullHealth = 1.15f;
		[SerializeField] private float pitchAtNoHealth = 0.9f;
		[SerializeField] private AudioSource audioSource;

		private HitMarker marker;

		private void Start()
		{
			marker = BulletPool.Instance.HitMarker;
			marker.Shown += HandleMarker;
		}

		private void OnEnable()
		{
			if (didStart) marker.Shown += HandleMarker;
		}

		private void OnDisable()
		{
			if (didStart) marker.Shown -= HandleMarker;
		}

		private void HandleMarker(bool killed, float healthFraction)
		{
			audioSource.pitch = killed ? 1 : Mathf.Lerp(pitchAtNoHealth, pitchAtFullHealth, healthFraction);
			audioSource.clip = killed ? killClip : hitClips[Random.Range(0, hitClips.Length)];
			audioSource.Play();
		}
	}
}
