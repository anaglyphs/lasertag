using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.MapEditor;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.NPCs;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Netcode.SyncVariables;
using Unity.Netcode;
using UnityEngine;

namespace Anaglyph.LaserTag.Objects.Gameplay.Flag
{
	/// <summary>A team flag carried back to the opposing team's base.</summary>
	[RequireComponent(typeof(Collider), typeof(MapObject))]
	public class Flag : NetworkBehaviour
	{
		public static List<Flag> AllFlags { get; } = new();

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void Init() => AllFlags.Clear();

		[SerializeField] private TeamOwner teamOwner;
		public byte Team => teamOwner.Team;

		public event Action<byte, Vector3> Taken = delegate { };
		public event Action<byte, Vector3> Captured = delegate { };

		private readonly NetworkVariable<NetworkBehaviourReference> holderSync = new();
		// Changes every time the flag is successfully picked up. Capture requests
		// carry this value so a late/repeated request cannot capture a later carry.
		private readonly NetworkVariable<uint> carryEpochSync = new();
		public PlayerAvatar Holder { get; private set; }
		public Bot BotHolder { get; private set; }
		private bool Claimed => !holderSync.Value.Equals(default(NetworkBehaviourReference));
		private static bool CapturesScore => MatchReferee.Settings.pointsPerFlagCapture > 0;
		private static bool CaptureEnabled => MatchReferee.State == MatchState.Playing && CapturesScore;

		// Retry unconfirmed requests across ownership changes. The holder and epoch
		// make repeated requests harmless.
		private float nextRequest, nextBotPickup;
		private bool carrierDeparted;

		[SerializeField] private Transform visual;
		private GameObject flagAndRing;

		[SerializeField] private Vector3 heldOffsetGlobal = new(0, -1, 0);
		[SerializeField] private Vector3 heldOffsetHeadRelative = new(0, 0, -0.2f);

		private Vector3 visualRestPos;
		private Quaternion visualRestRotation;
		private Collider pickupZone;

		public const string Tag = "Flag";

		private void Awake()
		{
			gameObject.tag = Tag;
			pickupZone = GetComponent<Collider>();
			flagAndRing = GetComponent<MapObject>().Visuals;
		}

		private void Start()
		{
			visualRestPos = visual.localPosition;
			visualRestRotation = visual.localRotation;
			SubscribeToVisibilityChanges();
		}

		private void OnEnable()
		{
			if (didStart) SubscribeToVisibilityChanges();
		}

		private void OnDisable()
		{
			if (!didStart) return;
			MatchReferee.StateChanged -= HandleMatchStateChanged;
			MapEditor.MapEditor.ActiveChanged -= HandleEditingChanged;
		}

		private void SubscribeToVisibilityChanges()
		{
			MatchReferee.StateChanged += HandleMatchStateChanged;
			MapEditor.MapEditor.ActiveChanged += HandleEditingChanged;
			UpdateVisibility();
		}

		private void HandleMatchStateChanged(MatchState state) => UpdateVisibility();
		private void HandleEditingChanged(bool editing) => UpdateVisibility();

		private void UpdateVisibility()
		{
			bool visible = MapEditor.MapEditor.IsActive || MatchReferee.State == MatchState.NotPlaying || CapturesScore;
			flagAndRing.SetActive(visible);
			pickupZone.enabled = visible;
		}

		public override void OnNetworkSpawn()
		{
			AllFlags.Add(this);
			MainPlayer.Died += OnDied;
			MatchReferee.StateChanged += HandleRoundReset;
			PlayerAvatar.RosterChanged += HandleRosterChanged;
			Bot.Spawned += HandleBotSpawn;

			holderSync.OnValueChanged += OnHolderSyncChanged;
			carryEpochSync.OnValueChanged += OnCarryEpochChanged;
			ResolveHolder();
		}

		// A joining peer can receive the flag before its carrier.
		protected override void OnNetworkSessionSynchronized()
		{
			ResolveHolder();
			if (IsOwner && Claimed && !Holder && !BotHolder) ReturnFlag();
		}

		protected override void OnOwnershipChanged(ulong previous, ulong current)
		{
			nextRequest = 0;
			if (!IsSpawned || !Claimed) return;
			if (carrierDeparted) ReturnFlag();
			else ResolveHolder();
		}

		public override void OnNetworkDespawn()
		{
			AllFlags.Remove(this);
			MainPlayer.Died -= OnDied;
			MatchReferee.StateChanged -= HandleRoundReset;
			PlayerAvatar.RosterChanged -= HandleRosterChanged;
			Bot.Spawned -= HandleBotSpawn;
			holderSync.OnValueChanged -= OnHolderSyncChanged;
			carryEpochSync.OnValueChanged -= OnCarryEpochChanged;
			nextRequest = nextBotPickup = 0;
			carrierDeparted = false;
			Holder = null;
			if (BotHolder) BotHolder.Despawned -= HandleBotDespawn;
			BotHolder = null;
		}

		private void OnHolderSyncChanged(NetworkBehaviourReference previous, NetworkBehaviourReference current)
		{
			carrierDeparted = false;
			ResolveHolder();
			nextRequest = 0;

			if (Holder) Taken.Invoke(Holder.Team, Holder.HeadTransform.position);
			else if (BotHolder) Taken.Invoke(BotHolder.Team, BotHolder.Eye);
		}

		private void OnCarryEpochChanged(uint previous, uint current)
		{
			// A holder update and its epoch can arrive independently. If this client
			// tried with the previous epoch, let it retry once the current carry is known.
			nextRequest = 0;
		}

		private void HandleRosterChanged(PlayerAvatar avatar)
		{
			if (!Claimed) return;
			if (Holder == avatar && !PlayerAvatar.All.ContainsKey(avatar.OwnerClientId))
				ReturnFlag();
			else if (!Holder && !BotHolder)
				ResolveHolder();
		}

		private void HandleBotSpawn(Bot bot)
		{
			if (Claimed && !Holder && !BotHolder) ResolveHolder();
		}

		private void ResolveHolder()
		{
			NetworkBehaviour holder = null;
			if (Claimed) holderSync.Value.TryGet(out holder);
			Holder = holder as PlayerAvatar;
			Bot bot = holder as Bot;
			if (BotHolder == bot) return;
			if (BotHolder) BotHolder.Despawned -= HandleBotDespawn;
			BotHolder = bot;
			if (BotHolder) BotHolder.Despawned += HandleBotDespawn;
		}

		private void HandleBotDespawn(Bot bot)
		{
			bot.Despawned -= HandleBotDespawn;
			BotHolder = null;
			ReturnFlag();
		}

		private void ReturnFlag()
		{
			// A disconnect can transfer ownership after this peer sees the carrier leave.
			carrierDeparted = true;
			if (IsSpawned && IsOwner && !NetworkManager.ShutdownInProgress)
				holderSync.Value = default;
		}

		private void OnDied(ulong killerId)
		{
			if (Holder != null && Holder == PlayerAvatar.Local)
			{
				nextRequest = 0;
				RequestDropRpc(carryEpochSync.Value);
			}
		}

		private void HandleRoundReset(MatchState state)
		{
			nextRequest = nextBotPickup = 0;

			if (IsOwner)
				holderSync.Value = default;
		}

		private void Update()
		{
			// A hidden or disconnected player cannot keep carrying an objective. Return it
			// through the same authority state used for ordinary drops.
			if (IsSpawned && IsOwner && !ReferenceEquals(Holder, null) && (!Holder || !Holder.CanInteract))
				holderSync.Value = default;

			if (!IsSpawned || !CaptureEnabled)
				return;

			// Different flags can have different owners. A late pickup for an abandoned
			// route must be returned even if the runner has already reached home.
			bool localBot = BotHolder && BotHolder.IsOwner && BotHolder.Health > 0;
			bool release = localBot && !BotHolder.IsRunnerFor(this);
			bool atHome = localBot ? BotHolder.IsInFriendlyBase :
				Holder && Holder == PlayerAvatar.Local && Holder.IsInFriendlyBase && Holder.CanInteract;
			if (!release && !atHome)
			{
				nextRequest = 0;
				return;
			}
			if (Time.unscaledTime < nextRequest) return;
			nextRequest = Time.unscaledTime + 0.5f;
			if (release) RequestDropRpc(carryEpochSync.Value);
			else RequestCaptureRpc(carryEpochSync.Value);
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

		public bool AvailableTo(byte team) =>
			IsSpawned && isActiveAndEnabled && pickupZone.enabled && CaptureEnabled && !Claimed && team != 0 && team != Team;

		public bool Contains(Vector3 point) => pickupZone.ClosestPoint(point) == point;

		public bool TryTake(Bot bot)
		{
			if (!bot.IsRunnerFor(this) || !AvailableTo(bot.Team) || !bot.CanReachFlag(this)) return false;
			if (Time.unscaledTime < nextBotPickup) return true;
			nextBotPickup = Time.unscaledTime + 0.5f;
			RequestBotTakeRpc(new NetworkBehaviourReference(bot), carryEpochSync.Value, MatchReferee.TimeRoundStarted);
			return true;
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
			else if (BotHolder)
			{
				Quaternion facing = BotHolder.transform.rotation;
				visual.SetPositionAndRotation(BotHolder.Eye + facing * heldOffsetHeadRelative + heldOffsetGlobal, facing);
			}
			else
			{
				visual.localPosition = visualRestPos;
				visual.localRotation = visualRestRotation;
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
			if (!IsOwner || Claimed || !PlayerAvatar.All.TryGetValue(sender, out PlayerAvatar player) || !CanTake(player))
				return;

			Take(player);
		}

		[Rpc(SendTo.Owner)]
		private void RequestBotTakeRpc(NetworkBehaviourReference runner, uint carryEpoch, float roundStarted, RpcParams rpc = default)
		{
			if (!IsOwner || carryEpoch != carryEpochSync.Value || roundStarted != MatchReferee.TimeRoundStarted ||
			    !runner.TryGet(out Bot bot) || !ValidRunner(bot, rpc.Receive.SenderClientId) || !AvailableTo(bot.Team)) return;
			if (bot.IsOwner && !bot.IsRunnerFor(this)) return;
			foreach (Flag flag in AllFlags)
				if (flag.BotHolder == bot) return;
			Take(bot);
		}

		private static bool ValidRunner(Bot bot, ulong sender) =>
			SyncBus.Active && sender == SyncBus.Current.OwnerClientId && bot.OwnerClientId == sender &&
			bot.IsSpawned && bot.Health > 0;

		private void Take(NetworkBehaviour carrier)
		{
			holderSync.Value = new NetworkBehaviourReference(carrier);
			carryEpochSync.Value++;
		}

		[Rpc(SendTo.Owner)]
		private void RequestDropRpc(uint carryEpoch, RpcParams rpc = default)
		{
			if (!IsOwner || carryEpoch != carryEpochSync.Value || !Claimed) return;
			ulong sender = rpc.Receive.SenderClientId;
			if (BotHolder)
			{
				if (!ValidRunner(BotHolder, sender)) return;
			}
			else if (!Holder || Holder.OwnerClientId != sender) return;

			holderSync.Value = default;
		}

		[Rpc(SendTo.Owner)]
		private void RequestCaptureRpc(uint carryEpoch, RpcParams rpc = default)
		{
			if (!IsOwner || !CaptureEnabled || carryEpoch != carryEpochSync.Value || !Claimed) return;
			ulong sender = rpc.Receive.SenderClientId;
			byte team;
			Vector3 position;
			if (BotHolder)
			{
				if (!ValidRunner(BotHolder, sender)) return;
				team = BotHolder.Team;
				position = BotHolder.Eye;
			}
			else
			{
				if (!PlayerAvatar.All.TryGetValue(sender, out PlayerAvatar player) || !player ||
				    player != Holder || !player.CanInteract) return;
				team = Holder.Team;
				position = Holder.HeadTransform.position;
			}
			if (team == 0 || team == Team) return;

			// Clearing the holder before raising the score makes this transition
			// idempotent: duplicate or delayed requests fail the holder/epoch checks.
			PlayerAvatar scorer = Holder;
			holderSync.Value = default;

			MatchReferee.Instance.Score(team, MatchReferee.Settings.pointsPerFlagCapture, scorer);
			AnnounceCapturedRpc(team, position);
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void AnnounceCapturedRpc(byte team, Vector3 position) => Captured.Invoke(team, position);
	}
}
