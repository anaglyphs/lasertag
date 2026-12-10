using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Placement;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;

namespace Anaglyph.LaserTag.Weapons.Placers
{
	/// <summary>
	/// A placed object with health, such as a shield or a turret. It takes the placer's team, breaks
	/// after taking enough damage from the other team, can be repaired by its own side, and a new
	/// match state clears it.
	/// </summary>
	[RequireComponent(typeof(Placeable), typeof(TeamOwner))]
	public class Structure : NetworkBehaviour, IDamageable, IProjectileDamageReceiver
	{
		[SerializeField, Min(1)] private float maxHealth = 300;

		[Tooltip("Remaining health from 1 to 0, on every peer.")]
		[SerializeField] private UnityEvent<float> onHealthFractionChanged = new();
		[SerializeField] private UnityEvent onBroken = new();

		private readonly NetworkVariable<float> healthSync = new();
		public float Health => healthSync.Value;
		public float MaxHealth => maxHealth;

		private TeamOwner teamOwner;
		public byte Team => teamOwner.Team;

		private void Awake()
		{
			TryGetComponent(out teamOwner);
			healthSync.OnValueChanged += OnHealthChanged;
		}

		public override void OnNetworkSpawn()
		{
			if (IsOwner)
			{
				healthSync.Value = maxHealth;
				teamOwner.teamSync.Value = MainPlayer.Instance != null ? MainPlayer.Instance.Team : (byte)0;
			}

			onHealthFractionChanged.Invoke(Health / maxHealth);
			MatchReferee.StateChanged += OnMatchStateChanged;
		}

		public override void OnNetworkDespawn()
		{
			MatchReferee.StateChanged -= OnMatchStateChanged;
		}

		private void OnMatchStateChanged(MatchState state)
		{
			if (IsOwner) NetworkObject.Despawn();
		}

		private void OnHealthChanged(float previous, float current) =>
			onHealthFractionChanged.Invoke(Mathf.Clamp01(current / maxHealth));

		/// <summary>
		/// Anyone on its team, which it keeps from when it was placed, so its placer is an enemy
		/// after switching sides. Without a team, only its placer.
		/// </summary>
		public bool IsFriendlyTo(ulong clientId)
		{
			if (Team == 0) return clientId == OwnerClientId;
			return PlayerAvatar.All.TryGetValue(clientId, out PlayerAvatar player) && player.Team == Team;
		}

		private bool IsStanding => IsSpawned && Health > 0;

		public void Damage(IDamageable.Data data)
		{
			if (IsStanding && !IsFriendlyTo(data.playerID)) DamageRpc(data.damage);
		}

		public void ReceiveProjectileHit(ProjectileHit hit)
		{
			if (!IsStanding || IsFriendlyTo(hit.damage.playerID)) return;
			DamageRpc(hit.damage.damage);
			IDamageable.NotifyDamageDealt(hit.position, this, hit.damage);
		}

		/// <returns>Whether the local player may repair it and it needed repair.</returns>
		public bool TryRepair(float amount)
		{
			if (!IsStanding || Health >= maxHealth || !IsFriendlyTo(NetworkManager.LocalClientId)) return false;
			RepairRpc(amount);
			return true;
		}

		[Rpc(SendTo.Owner)]
		private void DamageRpc(float damage)
		{
			if (Health <= 0) return;
			healthSync.Value = Mathf.Max(0, Health - damage);
			if (Health > 0) return;

			// sent ahead of the despawn, which may otherwise arrive before the zero health
			BreakRpc();
			NetworkObject.Despawn();
		}

		[Rpc(SendTo.Owner)]
		private void RepairRpc(float amount)
		{
			if (Health <= 0) return;
			healthSync.Value = Mathf.Min(maxHealth, Health + amount);
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void BreakRpc() => onBroken.Invoke();
	}
}
