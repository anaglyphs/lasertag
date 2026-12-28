using System;
using Anaglyph.LaserTag;
using UnityEngine;

namespace Anaglyph.Netcode
{
	[RequireComponent(typeof(AudioSource))]
	public class GlobalEventSoundEffects : MonoBehaviour
	{
		[SerializeField] private AudioClip connected;
		[SerializeField] private AudioClip disconnected;
		[SerializeField] private AudioClip ready;

		private AudioSource audioSource;

		private void Awake()
		{
			TryGetComponent(out audioSource);
		}

		private void Start()
		{
			NetcodeManagement.StateChanged += OnNetworkStateChanged;

			ColocationManager.LocalizedChanged += OnLocalizationChanged;
		}

		private void OnLocalizationChanged(bool localized)
		{
			if (localized && NetcodeManagement.State == NetcodeState.Connected)
				audioSource.PlayOneShot(ready);
		}

		private void OnDestroy()
		{
			NetcodeManagement.StateChanged -= OnNetworkStateChanged;
		}

		private void OnNetworkStateChanged(NetcodeState state)
		{
			AudioClip play = null;

			switch (state)
			{
				case NetcodeState.Connected:
					play = connected;
					break;
				case NetcodeState.Disconnected:
					play = disconnected;
					break;
				default:
					return;
			}

			if (play != null) audioSource.PlayOneShot(play);
		}
	}
}
