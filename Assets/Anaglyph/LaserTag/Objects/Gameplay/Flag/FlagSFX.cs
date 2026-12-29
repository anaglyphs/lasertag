using Anaglyph.Audio;
using Anaglyph.LaserTag.Player;
using UnityEngine;

namespace Anaglyph.LaserTag.Objects.Gameplay.Flag
{
	public class FlagSFX : MonoBehaviour
	{
		[SerializeField] private Flag flag;

		[SerializeField] private AudioClip scored;
		[SerializeField] private AudioClip enemyCapturedFlag;
		[SerializeField] private AudioClip enemyStoleFlag;

		private void OnEnable()
		{
			flag.Taken += HandleTake;
			flag.Captured += HandleCapture;
		}

		private void OnDisable()
		{
			flag.Taken -= HandleTake;
			flag.Captured -= HandleCapture;
		}

		private void HandleTake(byte team, Vector3 position)
		{
			if (PlayerAvatar.Local?.Team != team)
				AudioPool.Play(enemyStoleFlag, position, priority: SoundPriority.Important);
		}

		private void HandleCapture(byte team, Vector3 position)
		{
			AudioClip clip = PlayerAvatar.Local && PlayerAvatar.Local.Team != team ? enemyCapturedFlag : scored;
			AudioPool.Play(clip, position, priority: SoundPriority.Important);
		}
	}
}
