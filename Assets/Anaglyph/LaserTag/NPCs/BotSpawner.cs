using System.Collections.Generic;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Objects.Gameplay.Base;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.AI;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Fills the empty team from its bases and runs one bot's decision work per frame.</summary>
	public sealed class BotSpawner : MonoBehaviour
	{
		[SerializeField] private Bot prefab;

		private readonly List<Bot> bots = new();
		private readonly Queue<float> respawns = new();
		private BotSquad squad;
		private BulletPool bullets;
		private NavMeshPath spawnPath;
		private EnvMesher mesher;
		private int scan;
		private byte team;
		private int rosterSize, eliminated, nextBot;
		private float nextSpawn;
		private float spawnSpacing;

		private int ReadyToSpawn => rosterSize - bots.Count - eliminated - respawns.Count;
		public bool Eliminated => rosterSize > 0 && eliminated >= rosterSize;

		public void ForgetHistory()
		{
			if (!didStart) return;
			squad.Clear();
			squad.Memory.Clear();
		}

		public void SetRoster(byte team, int size)
		{
			if (this.team != team)
			{
				Clear();
				ForgetHistory();
				respawns.Clear();
				eliminated = 0;
				this.team = team;
			}

			rosterSize = size;
			TrimTo(Mathf.Max(0, rosterSize - eliminated));
			while (bots.Count + respawns.Count > size) respawns.Dequeue();
		}

		private void Start()
		{
			squad = new BotSquad(bots);
			bullets = BulletPool.Instance;
			spawnPath = new();
			spawnSpacing = prefab.GetComponent<NavMeshAgent>().radius * 2 + 0.04f;
			mesher = EnvMesher.Instance;
			Subscribe();
		}

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			// The spawner is disabled between rounds, including during a possible scan reset.
			if (scan != mesher.ChunksClearedCount) squad.Memory.Clear();
			scan = mesher.ChunksClearedCount;
			nextSpawn = 0;
			mesher.ChunksCleared += HandleScanCleared;
			PlayerAvatar.RosterChanged += squad.Forget;
			PlayerAvatar.BotShotLanded += squad.Memory.Learning.ConfirmHit;
			bullets.ShotLaunched += HandleShot;
		}

		private void OnDisable()
		{
			if (didStart)
			{
				mesher.ChunksCleared -= HandleScanCleared;
				PlayerAvatar.RosterChanged -= squad.Forget;
				PlayerAvatar.BotShotLanded -= squad.Memory.Learning.ConfirmHit;
				bullets.ShotLaunched -= HandleShot;
			}
			Clear();
			respawns.Clear();
			rosterSize = eliminated = 0;
		}

		private void HandleScanCleared()
		{
			scan = mesher.ChunksClearedCount;
			squad.Memory.Clear();
			Clear();
		}

		private void HandleShot(ulong owner, Bullet.ShotData shot)
		{
			if (shot.fromBot || shot.hitsShooter || bots.Count == 0 || !SyncBus.IsAuthority ||
			    !PlayerAvatar.All.TryGetValue(owner, out PlayerAvatar player) || player.Team == team ||
			    !player.CanInteract || !player.IsRoundParticipant) return;
			squad.ObserveShot(player, shot.ray, BotCover.ObstacleMask);
		}

		private void Clear()
		{
			if (didStart) squad.Clear();
			TrimTo(0);
		}

		private void TrimTo(int count)
		{
			while (bots.Count > count)
			{
				Bot bot = bots[^1];
				bots.RemoveAt(bots.Count - 1);
				bot.Despawned -= HandleDespawn;
				if (bot.IsSpawned && bot.IsOwner && !bot.NetworkManager.ShutdownInProgress)
					bot.NetworkObject.Despawn();
			}
		}

		private void HandleDespawn(Bot bot)
		{
			bot.Despawned -= HandleDespawn;
			bots.Remove(bot);
			// Losing the floor during a rescan doesn't cost the team a life.
			if (bot.Health > 0) return;
			if (MatchReferee.Settings.respawnCondition == RespawnCondition.NextRound)
				eliminated++;
			else
				respawns.Enqueue(Time.time + MatchReferee.Settings.respawnSeconds);
		}

		private void Update()
		{
			if (!SyncBus.Active || !SyncBus.IsAuthority) return;

			while (respawns.Count > 0 && Time.time >= respawns.Peek()) respawns.Dequeue();
			if (ReadyToSpawn > 0 && Time.time >= nextSpawn)
			{
				SpawnWave(ReadyToSpawn);
				nextSpawn = ReadyToSpawn > 0 ? Time.time + 0.25f : 0;
			}

			using (new AndroidTrace("BotSquad.Listen"))
				squad.Listen(team);
			if (bots.Count == 0) return;
			if (nextBot >= bots.Count) nextBot = 0;
			bots[nextBot++].Think();
		}

		private void SpawnWave(int count)
		{
			using AndroidTrace trace = new("BotSpawner.SpawnWave");
			Base home = null;
			Base enemy = null;
			int homes = 0, enemies = 0;
			foreach (Base location in Base.AllBases)
			{
				if (!location || !location.isActiveAndEnabled || location.Team == 0) continue;
				if (location.Team == team)
				{
					homes++;
					if (Random.Range(0, homes) == 0) home = location;
				}
				else
				{
					enemies++;
					if (Random.Range(0, enemies) == 0) enemy = location;
				}
			}

			if (!home || !enemy || !TryBaseFloor(enemy, Vector3.zero, out Vector3 goal)) return;

			float angle = Random.Range(0, 360f);
			int first = bots.Count;
			int slots = Mathf.Min(count, 7);
			int pathsChecked = 0;
			for (int i = 0; i <= slots + 7 && bots.Count - first < count; i++)
			{
				// Fill a ring, then its center and any gaps left by obstacles.
				bool center = i == (count == 1 ? 0 : slots);
				float yaw = i <= slots ? 360f * i / slots : 360f * (i - slots - 0.5f) / 7;
				Vector3 direction = Quaternion.Euler(0, angle + yaw, 0) * Vector3.forward;
				Vector3 offset = center ? Vector3.zero : direction * 0.95f;
				if (!TryBaseFloor(home, offset, out Vector3 position) || !HasSeparation(position) ||
				    !BotCover.FitsAt(position)) continue;

				// A direct link to the first spawn establishes the same route to the enemy base.
				if (bots.Count == first || NavMesh.Raycast(position, bots[first].transform.position, out _, NavMesh.AllAreas))
				{
					if (pathsChecked >= 2)
					{
						if (bots.Count == first) return;
						continue;
					}
					pathsChecked++;
					if (!NavMesh.CalculatePath(position, goal, NavMesh.AllAreas, spawnPath) ||
					    spawnPath.status != NavMeshPathStatus.PathComplete) continue;
				}

				Vector3 facing = Vector3.ProjectOnPlane(goal - position, Vector3.up);
				if (facing.sqrMagnitude < 0.01f) facing = direction;
				Bot bot = Instantiate(prefab, position, Quaternion.LookRotation(facing));
				bots.Add(bot);
				bot.Despawned += HandleDespawn;
				bot.Spawn(team, goal, squad);
			}
		}

		private bool TryBaseFloor(Base location, Vector3 offset, out Vector3 floor)
		{
			Vector3 point = location.transform.position + offset;
			if (BotCover.TryFloorBelow(point + Vector3.up, out floor) &&
			    location.Contains(floor + Vector3.up)) return true;

			if (!NavMesh.SamplePosition(point, out NavMeshHit hit, 1.25f, NavMesh.AllAreas)) return false;
			floor = hit.position;
			return location.Contains(floor + Vector3.up) && BotCover.HasFloor(floor);
		}

		private bool HasSeparation(Vector3 position)
		{
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!player.HasSpatialPresence) continue;
				Vector3 head = player.HeadTransform.position;
				if (Vector3.ProjectOnPlane(head - position, Vector3.up).sqrMagnitude >= 2.25f) continue;
				if (!BotCover.TryFloorBelow(head, out Vector3 floor) ||
				    (floor - position).sqrMagnitude < 2.25f) return false;
			}

			foreach (Bot bot in bots)
				if ((bot.transform.position - position).sqrMagnitude < spawnSpacing * spawnSpacing)
					return false;
			return true;
		}
	}
}
