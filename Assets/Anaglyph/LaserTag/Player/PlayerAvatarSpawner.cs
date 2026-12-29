using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Unity.Netcode;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>
	/// Keeps one player NetworkObject for the connection. Participation and alignment
	/// control its spatial presence, not its lifetime or synchronized attributes.
	/// </summary>
	public class PlayerAvatarSpawner : MonoBehaviour
	{
		public static PlayerAvatarSpawner Instance { get; private set; }

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => Instance = null;

		[SerializeField] private GameObject avatarPrefab;

		private NetworkObject spawned;

		private bool participating = true;
		private bool hasCameraAccess = true;
		public bool IsParticipating => participating && hasCameraAccess && !HeadsetConfiguration.IsOperatorDevice;

		private void Awake()
		{
			Instance = this;
		}

		private void Start() => Subscribe();

		private void OnEnable()
		{
			if (didStart)
				Subscribe();
		}

		private void OnDisable()
		{
			NetcodeManagement.StateChanged -= OnNetworkStateChange;
			SyncBus.Activated -= OnSessionStarted;
		}

		private void Subscribe()
		{
			NetcodeManagement.StateChanged += OnNetworkStateChange;
			SyncBus.Activated += OnSessionStarted;
			Handle();
		}

		private void OnDestroy()
		{
			if (Instance == this)
				Instance = null;
		}

		private void OnNetworkStateChange(NetcodeState state) => Handle();
		private void OnSessionStarted() => Handle();

		internal void SetCameraAccess(bool granted)
		{
			if (hasCameraAccess == granted) return;
			hasCameraAccess = granted;
			PlayerAvatar.Local?.RefreshParticipation();
		}

		public void SetIsParticipating(bool isParticipating)
		{
			participating = isParticipating;
			PlayerAvatar.Local?.RefreshParticipation();
		}

		private void Handle()
		{
			bool shouldExist = NetcodeManagement.State == NetcodeState.Connected;

			if (shouldExist && spawned == null)
				Spawn();
			else if (!shouldExist && spawned != null)
			{
				// a disconnect already tore the avatar down for us
				if (NetcodeManagement.State == NetcodeState.Connected && spawned.IsSpawned)
					spawned.Despawn();

				spawned = null;
			}
		}

		private void Spawn()
		{
			NetworkManager manager = NetworkManager.Singleton;

			if (!manager.IsConnectedClient)
				return;

			spawned = NetworkObject.InstantiateAndSpawn(avatarPrefab,
				manager, manager.LocalClientId, true, true);
		}
	}
}
