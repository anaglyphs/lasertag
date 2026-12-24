using System.Collections.Generic;
using Anaglyph.LaserTag.Player;
using UnityEngine;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Estimates the value of recent squad decisions and the habits of individual opponents.</summary>
	public sealed class BotLearning
	{
		public enum Tactic { Approach, Peek, Flank, Withdraw }

		// One prior success and failure keep sparse observations close to even odds.
		private struct Evidence
		{
			private float successes, trials, updated;

			public void Add(float outcome, float weight)
			{
				successes += outcome * weight;
				trials += weight;
			}

			public readonly float Bias => (2 * successes - trials) / (2 + trials);

			public readonly float RecentBias => Bias * Freshness;
			private readonly float Freshness => Mathf.Clamp01(1 - (Time.time - updated) / 600);

			public void Observe(bool observed)
			{
				float factor = Freshness * 0.85f;
				successes *= factor;
				trials *= factor;
				updated = Time.time;
				Add(observed ? 1 : 0, 1);
			}
		}

		/// <summary>Tracks where a player reappears and whether they close in after a hit.</summary>
		public sealed class Habits
		{
			public readonly PlayerAvatar player;
			private Evidence returns, pushes;

			public Habits(PlayerAvatar player) => this.player = player;

			public float ReturnBias => returns.RecentBias;
			public float PushBias => pushes.RecentBias;
			public void ObserveReturn(bool nearby) => returns.Observe(nearby);
			public void ObservePush(bool closer) => pushes.Observe(closer);
		}

		private struct Attempt
		{
			public int id;
			public Tactic tactic;
			public bool cautious, arrived, hit, hurt, died;
			public int aimedShots;
			public Vector3 position;
			public float time;

			// A trade counts once. Unanswered suppression and interrupted moves have no combat result.
			public readonly float Outcome(float now)
			{
				if (died) return 0;
				if (hit) return hurt ? 0.5f : 1;
				if (hurt) return 0;
				return aimedShots >= 3 && now - time > 0.6f ? 0.25f : -1;
			}
		}

		private struct Shot
		{
			public ushort id;
			public int attempt;
			public PlayerAvatar target;
			public Vector3 position;
		}

		private readonly Attempt[] attempts = new Attempt[128];
		private readonly Shot[] shots = new Shot[256];
		private readonly List<Habits> opponents = new();
		private int sequence;

		public Habits For(PlayerAvatar player)
		{
			opponents.RemoveAll(profile => !profile.player || !profile.player.IsSpawned);
			foreach (Habits profile in opponents)
				if (profile.player == player) return profile;
			Habits created = new(player);
			opponents.Add(created);
			return created;
		}

		public void Clear()
		{
			opponents.Clear();
			System.Array.Clear(attempts, 0, attempts.Length);
			ClearShots();
		}

		public void ClearShots() => System.Array.Clear(shots, 0, shots.Length);

		public int Begin(Tactic tactic, bool cautious)
		{
			int id = ++sequence;
			attempts[id % attempts.Length] = new Attempt { id = id, tactic = tactic, cautious = cautious };
			return id;
		}

		public void Arrive(int id, Vector3 position)
		{
			ref Attempt attempt = ref attempts[id % attempts.Length];
			if (attempt.id != id) return;
			attempt.arrived = true;
			attempt.position = position;
			attempt.time = Time.time;
		}

		public void TakeDamage(int id, Vector3 position, bool died)
		{
			ref Attempt attempt = ref attempts[id % attempts.Length];
			if (attempt.id != id) return;
			attempt.hurt = true;
			attempt.died = died;
			attempt.position = position;
			attempt.time = Time.time;
		}

		public void Fire(int id, ushort shotId, PlayerAvatar target, Vector3 position, bool aimed)
		{
			ref Attempt attempt = ref attempts[id % attempts.Length];
			if (attempt.id != id || attempt.hit) return;
			shots[shotId % shots.Length] = new Shot { id = shotId, attempt = id, target = target, position = position };
			if (!aimed || attempt.hurt) return;
			attempt.aimedShots++;
			attempt.position = position;
			attempt.time = Time.time;
		}

		public void ConfirmHit(PlayerAvatar player, ushort shotId)
		{
			Shot shot = shots[shotId % shots.Length];
			if (shot.id != shotId || shot.target != player) return;
			ref Attempt attempt = ref attempts[shot.attempt % attempts.Length];
			if (attempt.id != shot.attempt || attempt.hit) return;
			attempt.hit = true;
			if (!attempt.hurt) attempt.position = shot.position;
			attempt.time = Time.time;
		}

		public float CautionAdvantage() => Advantage(true);
		public float FlankAdvantage() => Advantage(false);

		private float Advantage(bool compareCaution)
		{
			Evidence preferred = default, alternative = default;
			float now = Time.time;
			foreach (Attempt attempt in attempts)
			{
				if (attempt.id == 0 || attempt.tactic == Tactic.Withdraw) continue;
				if (!compareCaution && attempt.tactic == Tactic.Approach) continue;
				float outcome = attempt.Outcome(now);
				if (outcome < 0) continue;
				float weight = Mathf.Clamp01(1 - (now - attempt.time) / 600);
				if (compareCaution ? attempt.cautious : attempt.tactic == Tactic.Flank)
					preferred.Add(outcome, weight);
				else alternative.Add(outcome, weight);
			}
			return Mathf.Clamp(preferred.Bias - alternative.Bias, -1, 1);
		}

		public float PositionBias(Vector3 point)
		{
			Evidence nearby = default;
			float now = Time.time;
			foreach (Attempt attempt in attempts)
			{
				if (attempt.id == 0) continue;
				float distance = (attempt.position - point).sqrMagnitude;
				if (distance >= 2.25f) continue;
				float weight = (1 - distance / 2.25f) * Mathf.Clamp01(1 - (now - attempt.time) / 600);
				float outcome = attempt.Outcome(now);
				if (outcome >= 0) nearby.Add(outcome, weight);
				else if (attempt.arrived) nearby.Add(1, weight * 0.35f);
			}
			return nearby.Bias;
		}
	}
}
