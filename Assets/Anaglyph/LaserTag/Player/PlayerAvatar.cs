using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Objects.Gameplay.Base;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.Netcode.SyncVariables;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Serialization;

namespace Anaglyph.LaserTag.Player
{
	[DefaultExecutionOrder(-500)]
	[RequireComponent(typeof(PlayerHeadsetStatus))]
	public class PlayerAvatar : NetworkBehaviour, IDamageable, IProjectileDamageReceiver
	{
		public const string Tag = "Player";

		[SerializeField] private Transform headTransform;
		[SerializeField] private SphereCollider helmet;
		[SerializeField] private Transform bodyTransform;
		[SerializeField] private Transform leftHandTransform;
		[SerializeField] private Transform rightHandTransform;

		// [SerializeField] private Transform torsoTransform;
		public Transform HeadTransform => headTransform;
		public Vector3 HeadCenter => helmet.transform.TransformPoint(helmet.center);
		public Transform LeftHandTransform => leftHandTransform;
		public Transform RightHandTransform => rightHandTransform;
		// public Transform TorsoTransform => torsoTransform;

		[FormerlySerializedAs("OnRespawned")] [SerializeField] private UnityEvent OnRespawn = new();
		public event Action Respawned = delegate { };

		[FormerlySerializedAs("OnKilled")] [SerializeField] private UnityEvent OnKill = new();
		public event Action Killed = delegate { };

		[FormerlySerializedAs("OnDamaged")] [SerializeField] private UnityEvent OnDamage = new();
		public event Action<float, ulong> Damaged = delegate { };
		private ProjectileHit? currentHit;

		public bool IsAlive => isAliveSync.Value;
		private readonly NetworkVariable<bool> isAliveSync = new(true);
		private struct ParticipationState : INetworkSerializeByMemcpy
		{
			public bool participating;
			public bool enteredPlay;
		}
		private readonly NetworkVariable<ParticipationState> participationSync = new();
		public PlayerHeadsetStatus HeadsetStatus { get; private set; }
		public bool IsAligned => HeadsetStatus != null && HeadsetStatus.IsAligned;
		public bool IsParticipating => IsSpawned && (IsOwner
			? PlayerAvatarSpawner.Instance != null && PlayerAvatarSpawner.Instance.IsParticipating
			: participationSync.Value.participating);
		/// <summary>World-space features are valid even when dead, for base-based respawning.</summary>
		public bool HasSpatialPresence => IsParticipating && IsAligned;
		public bool IsInPlay => HasSpatialPresence && (MatchReferee.State == MatchState.NotPlaying || IsRoundParticipant);
		public bool CanInteract => IsInPlay && IsAlive;
		/// <summary>Alignment loss does not remove an established player from elimination accounting.</summary>
		public bool IsRoundParticipant => IsParticipating && participationSync.Value.enteredPlay && Team != 0;
		public event Action<bool> SpatialPresenceChanged = delegate { };
		private bool hadSpatialPresence;

		/// <summary>Owner only - the local player's life is the source of truth.</summary>
		internal void SetAlive(bool isAlive) => isAliveSync.Value = isAlive;

		private readonly NetworkVariable<float> healthSync = new(MatchSettings.MaxHealth);

		/// <summary>
		/// Follows the owner's authoritative health, but drops the instant a hit lands here so
		/// hit feedback doesn't wait a round trip. Weapons fire faster than the owner can answer,
		/// so reading the synced value alone would report several bullets in a row as the same hit.
		/// </summary>
		public float Health { get; private set; } = MatchSettings.MaxHealth;
		public float MaxHealth => MatchSettings.MaxHealth;

		/// <summary>Owner only - the local player's health is the source of truth. Synced in whole points, rounded up so a living player never reads as 0.</summary>
		internal void SetHealth(float health) => healthSync.Value = Mathf.Ceil(health);

		[SerializeField] private TeamOwner teamOwner;
		public TeamOwner TeamOwner => teamOwner;

		public byte Team => teamOwner.Team;

		public bool IsInBase => OccupiedBase != null;
		public bool IsInFriendlyBase { get; private set; }
		public event Action<bool> InFriendlyBaseChanged = delegate { };
		public Base OccupiedBase { get; private set; }

		public NetworkVariable<int> scoreSync = new();
		public int Score => scoreSync.Value;

		/// <summary>Device diagnostics for the operator panel. Sampled by the owner.</summary>
		public HeadsetTelemetry Telemetry => HeadsetStatus != null ? HeadsetStatus.Telemetry : HeadsetTelemetry.Unknown;

		public static PlayerAvatar Local { get; private set; }
		public static Dictionary<ulong, PlayerAvatar> All { get; private set; } = new();
		public static List<PlayerAvatar> OtherPlayers { get; private set; } = new();
		public static event Action<PlayerAvatar> RosterChanged = delegate { };
		public static event Action<PlayerAvatar, ushort> BotShotLanded = delegate { };
		public static event Action<PlayerAvatar, PlayerAvatar> OnPlayerKilledPlayer = delegate { };

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Init()
		{
			All = new Dictionary<ulong, PlayerAvatar>();
			OtherPlayers = new List<PlayerAvatar>();
			Local = null;
			RosterChanged = delegate { };
			BotShotLanded = delegate { };
			OnPlayerKilledPlayer = delegate { };
		}

		private void Awake()
		{
			HeadsetStatus = GetComponent<PlayerHeadsetStatus>();
			Killed += delegate { if (HasSpatialPresence) OnKill.Invoke(); };
			Damaged += delegate { if (HasSpatialPresence) OnDamage.Invoke(); };
			Respawned += delegate { if (HasSpatialPresence) OnRespawn.Invoke(); };

			healthSync.OnValueChanged += delegate(float _, float health) { Health = health; };

			isAliveSync.OnValueChanged += delegate(bool wasAlive, bool isAlive)
			{
				if (wasAlive && !isAlive)
					Killed.Invoke();
				else if (!wasAlive && isAlive)
					Respawned.Invoke();
			};
		}

		private void OnValidate()
		{
			TryGetComponent(out teamOwner);
		}

		private void Start() => Subscribe();

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			teamOwner.TeamChanged += HandleTeamChange;
			participationSync.OnValueChanged += HandleParticipationChange;
			if (IsSpawned) RosterChanged.Invoke(this);
		}

		private void OnDisable()
		{
			if (!didStart) return;
			teamOwner.TeamChanged -= HandleTeamChange;
			participationSync.OnValueChanged -= HandleParticipationChange;
		}

		private void HandleTeamChange(byte team) => RosterChanged.Invoke(this);

		private void HandleParticipationChange(ParticipationState previous, ParticipationState current) =>
			RosterChanged.Invoke(this);

		public override void OnNetworkSpawn()
		{
			if (IsOwner)
				Local = this;
			else
				OtherPlayers.Add(this);

			All[OwnerClientId] = this;

			// synced values arrive before spawn, so nothing raises OnValueChanged for them
			Health = healthSync.Value;
			RefreshParticipation();
			if (didStart) RosterChanged.Invoke(this);
		}

		public override void OnNetworkDespawn()
		{
			SetSpatialPresence(false);
			OtherPlayers.Remove(this);
			All.Remove(OwnerClientId);
			RosterChanged.Invoke(this);

			// leaving this pointing at a destroyed avatar makes every `Local?.` call throw
			if (Local == this)
				Local = null;
		}

		private void Update()
		{
			if (!IsSpawned)
				return;

			RefreshParticipation();
			Vector3 head = headTransform.position;
			RefreshBaseState(head);

			Vector3 body = head - new Vector3(0, 0.85f, 0);
			Vector3 flatForw = headTransform.forward;
			flatForw.y = 0;
			if (flatForw.sqrMagnitude > 1e-6f)
				bodyTransform.SetPositionAndRotation(body, Quaternion.LookRotation(flatForw.normalized, Vector3.up));
			else bodyTransform.position = body;
		}

		internal void RefreshParticipation()
		{
			if (!IsSpawned) return;
			if (IsOwner) participationSync.Value = new ParticipationState
			{
				participating = IsParticipating,
				enteredPlay = participationSync.Value.enteredPlay || HasSpatialPresence
			};
			SetSpatialPresence(HasSpatialPresence);
		}

		private void SetSpatialPresence(bool present)
		{
			if (hadSpatialPresence == present) return;
			hadSpatialPresence = present;
			if (!present)
			{
				OccupiedBase = null;
				if (IsInFriendlyBase)
				{
					IsInFriendlyBase = false;
					InFriendlyBaseChanged.Invoke(false);
				}
			}
			SpatialPresenceChanged.Invoke(present);
		}

		private void RefreshBaseState(Vector3 head)
		{
			Base occupied = null;

			foreach (Base b in Base.AllBases)
			{
				if (!hadSpatialPresence) break;
				if (!b.isActiveAndEnabled || !b.Contains(head))
					continue;

				if (b.Team == Team)
				{
					occupied = b;
					break;
				}

				occupied ??= b;
			}

			OccupiedBase = occupied;

			if (IsOwner && occupied != null && occupied.Team != Team &&
			    (MatchReferee.State != MatchState.Playing || Team == 0))
				teamOwner.teamSync.Value = occupied.Team;

			bool inFriendly = occupied != null && occupied.Team == Team;
			if (IsInFriendlyBase == inFriendly)
				return;

			IsInFriendlyBase = inFriendly;
			InFriendlyBaseChanged.Invoke(inFriendly);
		}

		private bool CanTakeDamage => CanInteract && MatchReferee.WeaponsAreLive;

		public void Damage(IDamageable.Data data)
		{
			if (!CanTakeDamage) return;
			DamageRpc(data.damage, data.playerID);
		}

		[Rpc(SendTo.Everyone)]
		public void DamageRpc(float damage, ulong damagedBy)
			=> ApplyDamage(damage, damagedBy);

		public bool UseSurfaceImpact => false;

		public void ReceiveProjectileHit(ProjectileHit hit)
		{
			if (CanTakeDamage) RequestProjectileDamageRpc(hit);
		}

		[Rpc(SendTo.Owner)]
		private void RequestProjectileDamageRpc(ProjectileHit hit, RpcParams rpc = default)
		{
			if (!IsOwner || !CanTakeDamage) return;
			if (hit.damage.playerID == ProjectileHit.BotId)
			{
				if (IsInFriendlyBase && MatchReferee.Settings.respawnCondition != RespawnCondition.NextRound) return;
				if (!IsRoundParticipant || MatchReferee.State != MatchState.Playing ||
				    MatchReferee.Instance.BotTeam == 0 || MatchReferee.Instance.BotTeam == Team ||
				    !SyncBus.Active || rpc.Receive.SenderClientId != SyncBus.Current.OwnerClientId) return;
			}
			else
			{
				if (rpc.Receive.SenderClientId != hit.damage.playerID) return;
				if (MatchReferee.State == MatchState.Playing &&
				    (!All.TryGetValue(hit.damage.playerID, out PlayerAvatar shooter) || !shooter.IsRoundParticipant)) return;
			}

			ApplyProjectileDamageRpc(hit);
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void ApplyProjectileDamageRpc(ProjectileHit hit)
		{
			IDamageable.Data data = hit.damage;
			// The owner has accepted this hit. Damage callbacks can end the round and despawn the squad.
			if (data.playerID == ProjectileHit.BotId)
				BotShotLanded.Invoke(this, hit.shotId);
			if (!ApplyDamage(data.damage, data.playerID, hit)) return;
			PlayerMasks.Recording?.Damage(this, hit);
			BulletPool.Instance.ShowHit(hit, selfHit: data.playerID == OwnerClientId);
			// A player caught in their own blast gets no hit sound.
			if (NetworkManager.LocalClientId == data.playerID && data.playerID != OwnerClientId)
				IDamageable.NotifyDamageDealt(hit.position, this, data);
		}

		private bool ApplyDamage(float damage, ulong damagedBy, ProjectileHit? hit = null)
		{
			if (!CanTakeDamage) return false;
			Health = Mathf.Max(0, Health - MatchReferee.Settings.ApplyDamageMultiplier(damage));

			// The local mirror reports a lethal hit synchronously during this callback.
			currentHit = hit;
			try
			{
				Damaged.Invoke(damage, damagedBy);
			}
			finally
			{
				currentHit = null;
			}
			return true;
		}

		internal void ReportDeath(ulong killerId)
		{
			SetAlive(false);
			ProjectileHit hit = currentHit ?? new ProjectileHit { position = HeadCenter };
			hit.damage.playerID = killerId;
			ShowDeathRpc(hit);
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void ShowDeathRpc(ProjectileHit hit)
		{
			ulong killerId = hit.damage.playerID;
			if (HasSpatialPresence)
				BulletPool.Instance.ShowDeath(hit, selfHit: killerId == OwnerClientId);

			if (All.TryGetValue(killerId, out PlayerAvatar killer))
				OnPlayerKilledPlayer.Invoke(killer, this);
		}

		[Rpc(SendTo.Owner)]
		public void CreditScoreRpc(int points, float roundStarted, RpcParams rpc = default)
		{
			if (!IsOwner || !SyncBus.Active || rpc.Receive.SenderClientId != SyncBus.Current.OwnerClientId) return;
			if (roundStarted != MatchReferee.TimeRoundStarted ||
			    MatchReferee.State is MatchState.Mustering or MatchState.Countdown) return;
			scoreSync.Value += points;
		}

		public void ResetScoreLocally()
		{
			scoreSync.Value = 0;
		}
	}
}
