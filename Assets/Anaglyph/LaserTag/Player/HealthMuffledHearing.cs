using Anaglyph.LaserTag.Matches;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>
	/// Muffles everything the local player hears as their health drops, fully muffled when dead.
	/// </summary>
	[RequireComponent(typeof(MainPlayer))]
	public class HealthMuffledHearing : MonoBehaviour
	{
		private const float ClearCutoffHz = 22000f;

		[SerializeField, Min(10f)] private float deadCutoffHz = 500f;

		[SerializeField] private AudioLowPassFilter listenerMuffle;

		private MainPlayer player;
		private AudioListener listener;

		private void Awake()
		{
			player = GetComponent<MainPlayer>();
			listener = listenerMuffle.GetComponent<AudioListener>();
		}

		private void Update()
		{
			float muffle = player.IsInPlay && listener.isActiveAndEnabled
				? 1f - Mathf.Clamp01(player.Health / MatchSettings.MaxHealth)
				: 0f;
			bool muffled = muffle > 0f;
			if (listenerMuffle.enabled != muffled) listenerMuffle.enabled = muffled;
			if (muffled)
				listenerMuffle.cutoffFrequency = ClearCutoffHz * Mathf.Pow(deadCutoffHz / ClearCutoffHz, muffle);
		}

		private void OnDisable()
		{
			if (listenerMuffle != null) listenerMuffle.enabled = false;
		}
	}
}
