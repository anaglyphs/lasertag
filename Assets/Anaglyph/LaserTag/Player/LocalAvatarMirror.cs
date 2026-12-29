using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Weapons;
using Unity.Netcode;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>
	/// The one place that knows both the local player and their networked avatar exist.
	/// Local state goes out onto the avatar; what the avatar learns from the network
	/// comes back in. Nothing else should reach across.
	/// </summary>
	public class LocalAvatarMirror : NetworkBehaviour
	{
		[SerializeField] private PlayerAvatar avatar;

		private MainPlayer player;

		private void OnValidate()
		{
			TryGetComponent(out avatar);
		}

		public override void OnNetworkSpawn()
		{
			if (!IsOwner)
				return;

			player = MainPlayer.Instance;
			if (player == null) return;

			MainPlayer.Died += OnDied;
			MainPlayer.Respawned += OnRespawned;

			avatar.Damaged += OnDamaged;
			avatar.InFriendlyBaseChanged += OnInFriendlyBaseChanged;
			avatar.TeamOwner.TeamChanged += OnTeamChanged;
			avatar.SpatialPresenceChanged += OnSpatialPresenceChanged;

			avatar.SetAlive(player.IsAlive);
			avatar.SetHealth(player.Health);
			player.SetInFriendlyBase(avatar.IsInFriendlyBase);
			player.SetTeam(avatar.Team);
			player.SetInPlay(avatar.HasSpatialPresence);
		}

		public override void OnNetworkDespawn()
		{
			if (!IsOwner || player == null)
				return;

			MainPlayer.Died -= OnDied;
			MainPlayer.Respawned -= OnRespawned;

			avatar.Damaged -= OnDamaged;
			avatar.InFriendlyBaseChanged -= OnInFriendlyBaseChanged;
			avatar.TeamOwner.TeamChanged -= OnTeamChanged;
			avatar.SpatialPresenceChanged -= OnSpatialPresenceChanged;

			player.SetInPlay(false);
			
			player.Respawn();
		}

		private void Update()
		{
			// the NetworkVariable only goes out when the whole-point value changes
			if (IsSpawned && IsOwner && player != null)
				avatar.SetHealth(player.Health);
		}

		private void OnDamaged(float damage, ulong damagedBy) => player.Damage(damage, damagedBy);
		private void OnInFriendlyBaseChanged(bool inFriendlyBase) => player.SetInFriendlyBase(inFriendlyBase);
		private void OnTeamChanged(byte team) => player.SetTeam(team);
		private void OnSpatialPresenceChanged(bool present) => player.SetInPlay(present);
		private void OnRespawned() => avatar.SetAlive(true);

		private void OnDied(ulong killerId)
		{
			avatar.ReportDeath(killerId);

			if (MatchReferee.State != MatchState.Playing || !avatar.IsRoundParticipant) return;

			if (killerId == ProjectileHit.BotId)
			{
				MatchReferee referee = MatchReferee.Instance;
				referee.Score(referee.BotTeam, MatchReferee.Settings.pointsPerKill);
				return;
			}

			if (!PlayerAvatar.All.TryGetValue(killerId, out PlayerAvatar killer))
				return;

			if (killer.IsRoundParticipant && killer.Team != avatar.Team)
				MatchReferee.Instance.Score(killer.Team, MatchReferee.Settings.pointsPerKill, killer);
		}
	}
}
