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
			flag.Taken += OnTaken;
			flag.Captured += OnCaptured;
		}

		private void OnDisable()
		{
			flag.Taken -= OnTaken;
			flag.Captured -= OnCaptured;
		}

		private void OnTaken(PlayerAvatar holder)
		{
			if (PlayerAvatar.Local?.Team != holder.Team)
			{
				Vector3 pos = holder.HeadTransform.position;
				AudioPool.Play(enemyStoleFlag, pos, priority: SoundPriority.Important);
			}
		}

		private void OnCaptured(PlayerAvatar holder)
		{
			Vector3 pos = holder.HeadTransform.position;
			AudioClip sfx = scored;

			if (PlayerAvatar.Local && PlayerAvatar.Local?.Team != holder.Team)
				sfx = enemyCapturedFlag;

			AudioPool.Play(sfx, pos, priority: SoundPriority.Important);
		}
	}
}