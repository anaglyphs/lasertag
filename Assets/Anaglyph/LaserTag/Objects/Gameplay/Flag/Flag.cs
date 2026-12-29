using System;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Unity.Netcode;
using UnityEngine;

namespace Anaglyph.LaserTag.Objects.Gameplay.Flag
{
	/// <summary>A team flag carried back to the opposing team's base.</summary>
	public class Flag : NetworkBehaviour
	{
		[SerializeField] private TeamOwner teamOwner;
		public byte Team => teamOwner.Team;

		public event Action<PlayerAvatar> Taken = delegate { };
		public event Action<PlayerAvatar> Captured = delegate { };

		private readonly NetworkVariable<NetworkBehaviourReference> holderSync = new();
		// Changes every time the flag is successfully picked up. Capture requests
		// carry this value so a late/repeated request cannot capture a later carry.
		private readonly NetworkVariable<uint> carryEpochSync = new();
		public PlayerAvatar Holder { get; private set; }
		private bool Claimed => !holderSync.Value.Equals(default(NetworkBehaviourReference));
		private static bool CaptureEnabled =>
			MatchReferee.State == MatchState.Playing && MatchReferee.Settings.pointsPerFlagCapture > 0;

		// This only prevents the local holder from sending the same request every
		// frame. Correctness comes from the authority-side holder/epoch checks.
		private bool captureRequested;

		[SerializeField] private Transform visual;

		[SerializeField] private Vector3 heldOffsetGlobal = new(0, -1, 0);
		[SerializeField] private Vector3 heldOffsetHeadRelative = new(0, 0, -0.2f);

		private Vector3 visualRestPos;

		public const string Tag = "Flag";

		private void Awake()
		{
			gameObject.tag = Tag;
		}

		private void Start()
		{
			visualRestPos = visual.localPosition;
		}

		public override void OnNetworkSpawn()
		{
			MainPlayer.Died += OnDied;
			MatchReferee.StateChanged += OnMatchStateChanged;
			PlayerAvatar.RosterChanged += HandleRosterChanged;

			holderSync.OnValueChanged += OnHolderSyncChanged;
			carryEpochSync.OnValueChanged += OnCarryEpochChanged;
			ResolveHolder();
		}

		// A joining peer can receive the flag before its carrier.
		protected override void OnNetworkSessionSynchronized() => ResolveHolder();

		public override void OnNetworkDespawn()
		{
			MainPlayer.Died -= OnDied;
			MatchReferee.StateChanged -= OnMatchStateChanged;
			PlayerAvatar.RosterChanged -= HandleRosterChanged;
			holderSync.OnValueChanged -= OnHolderSyncChanged;
			carryEpochSync.OnValueChanged -= OnCarryEpochChanged;
			captureRequested = false;
			Holder = null;
		}

		private void OnHolderSyncChanged(NetworkBehaviourReference previous, NetworkBehaviourReference current)
		{
			ResolveHolder();
			if (Holder != PlayerAvatar.Local)
				captureRequested = false;

			if (Holder != null)
				Taken.Invoke(Holder);
		}

		private void OnCarryEpochChanged(uint previous, uint current)
		{
			// A holder update and its epoch can arrive independently. If this client
			// tried with the previous epoch, let it retry once the current carry is known.
			captureRequested = false;
		}

		private void HandleRosterChanged(PlayerAvatar avatar)
		{
			if (!Claimed) return;
			if (IsOwner && Holder == avatar && !PlayerAvatar.All.ContainsKey(avatar.OwnerClientId))
				holderSync.Value = default;
			else if (!Holder)
				ResolveHolder();
		}

		private void ResolveHolder()
		{
			holderSync.Value.TryGet(out PlayerAvatar holder);
			Holder = holder;
		}

		private void OnDied(ulong killerId)
		{
			if (Holder != null && Holder == PlayerAvatar.Local)
			{
				captureRequested = false;
				RequestDropRpc();
			}
		}

		private void OnMatchStateChanged(MatchState state)
		{
			captureRequested = false;

			if (IsOwner)
				holderSync.Value = default;
		}

		private void Update()
		{
			// A hidden or disconnected player cannot keep carrying an objective. Return it
			// through the same authority state used for ordinary drops.
			if (IsSpawned && IsOwner && !ReferenceEquals(Holder, null) && (!Holder || !Holder.CanInteract))
				holderSync.Value = default;

			if (!IsSpawned || !CaptureEnabled || !PlayerAvatar.Local)
				return;

			if (Holder == PlayerAvatar.Local && PlayerAvatar.Local.IsInFriendlyBase && PlayerAvatar.Local.CanInteract)
			{
				if (!captureRequested)
				{
					captureRequested = true;
					RequestCaptureRpc(carryEpochSync.Value);
				}
			}
			else
			{
				captureRequested = false;
			}
		}

		private void OnTriggerStay(Collider other)
		{
			if (!IsSpawned || Claimed || !other.CompareTag(PlayerAvatar.Tag))
				return;

			PlayerAvatar player = other.GetComponentInParent<PlayerAvatar>();
			if (player != null && player == PlayerAvatar.Local && CanTake(player))
				RequestTakeRpc();
		}

		private bool CanTake(PlayerAvatar player)
		{
			if (!player.CanInteract || player.Team == 0 || player.Team == Team) return false;
			// Only a base that could immediately score this flag must block a pickup.
			if (MatchReferee.State == MatchState.NotPlaying) return !player.IsInBase;
			return CaptureEnabled && !player.IsInFriendlyBase;
		}

		private void LateUpdate()
		{
			if (Holder && Holder.CanInteract)
			{
				Vector3 heldPosHeadRelative = Holder.HeadTransform.TransformPoint(heldOffsetHeadRelative);
				visual.position = heldPosHeadRelative + heldOffsetGlobal;

				Vector3 headForw = Holder.HeadTransform.forward;
				Vector3 headForwFlat = new(headForw.x, 0, headForw.z);
				if (headForwFlat.sqrMagnitude > 1e-6f)
					visual.rotation = Quaternion.LookRotation(headForwFlat.normalized, Vector3.up);
			}
			else
			{
				visual.localPosition = visualRestPos;
			}
		}

		// The flag owner is the single writer for holder state. Requests are validated
		// against the RPC sender so clients cannot act on behalf of another player.
		// A player's own position is only accurate on its own device, so the holder
		// decides when it stands in its base - the same way it owns its own health.

		[Rpc(SendTo.Owner)]
		private void RequestTakeRpc(RpcParams rpc = default)
		{
			ulong sender = rpc.Receive.SenderClientId;
			if (Claimed || !PlayerAvatar.All.TryGetValue(sender, out PlayerAvatar player) || !CanTake(player))
				return;

			holderSync.Value = new NetworkBehaviourReference(player);
			carryEpochSync.Value++;
		}

		[Rpc(SendTo.Owner)]
		private void RequestDropRpc(RpcParams rpc = default)
		{
			if (!holderSync.Value.TryGet(out PlayerAvatar holder) ||
			    holder.OwnerClientId != rpc.Receive.SenderClientId)
				return;

			holderSync.Value = default;
		}

		[Rpc(SendTo.Owner)]
		private void RequestCaptureRpc(uint carryEpoch, RpcParams rpc = default)
		{
			ulong sender = rpc.Receive.SenderClientId;
			if (!PlayerAvatar.All.TryGetValue(sender, out PlayerAvatar player))
				return;

			if (!CaptureEnabled ||
			    carryEpoch != carryEpochSync.Value ||
			    !holderSync.Value.TryGet(out PlayerAvatar holder) ||
			    holder != player ||
			    !player.CanInteract ||
			    player.Team == 0 ||
			    player.Team == Team)
				return;

			// Clearing the holder before raising the score makes this transition
			// idempotent: duplicate or delayed requests fail the holder/epoch checks.
			holderSync.Value = default;

			MatchReferee.Instance.Score(player.Team, MatchReferee.Settings.pointsPerFlagCapture, player);
			AnnounceCapturedRpc(sender);
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void AnnounceCapturedRpc(ulong id)
		{
			if (PlayerAvatar.All.TryGetValue(id, out PlayerAvatar player))
				Captured.Invoke(player);
		}
	}
}
