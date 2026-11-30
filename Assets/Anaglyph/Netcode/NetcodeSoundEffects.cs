using System;
using UnityEngine;

namespace Anaglyph.Netcode
{
	[RequireComponent(typeof(AudioSource))]
	public class NetcodeSoundEffects : MonoBehaviour
	{
		[SerializeField] private AudioClip connected;
		[SerializeField] private AudioClip disconnected;

		private AudioSource audioSource;

		private void Awake()
		{
			TryGetComponent(out audioSource);
		}

		private void Start()
		{
			NetcodeManagement.StateChanged += OnNetworkStateChanged;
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

			audioSource.PlayOneShot(play);
		}
	}
}
