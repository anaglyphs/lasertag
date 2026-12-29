using UnityEngine;

namespace Anaglyph.LaserTag.Matches
{
	/// <summary>Plays round cues and stops a countdown when players leave their bases.</summary>
	public class RefereeSounds : MonoBehaviour
	{
		[SerializeField] private AudioSource audioSource;

		[SerializeField] private AudioClip queue;
		[SerializeField] private AudioClip countdown;
		[SerializeField] private AudioClip siren;
		[SerializeField] private AudioClip finish;

		private bool countingDown;

		private void Start() => Subscribe();

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			MatchReferee.StateChanged += HandleStateChange;
			MatchReferee.MatchFinished += OnMatchFinished;
			MatchReferee.RoundFinished += OnMatchFinished;
		}

		private void OnDisable()
		{
			if (!didStart) return;
			countingDown = false;
			audioSource.Stop();
			MatchReferee.StateChanged -= HandleStateChange;
			MatchReferee.MatchFinished -= OnMatchFinished;
			MatchReferee.RoundFinished -= OnMatchFinished;
		}

		private void HandleStateChange(MatchState state)
		{
			if (countingDown && state != MatchState.Playing) audioSource.Stop();
			countingDown = state == MatchState.Countdown;
			switch (state)
			{
				case MatchState.Mustering:
					audioSource.PlayOneShot(queue);
					break;

				case MatchState.Countdown:
					audioSource.PlayOneShot(countdown);
					break;

				case MatchState.Playing:
					audioSource.PlayOneShot(siren);
					break;
			}
		}

		private void OnMatchFinished()
		{
			audioSource.PlayOneShot(finish);
		}
	}
}