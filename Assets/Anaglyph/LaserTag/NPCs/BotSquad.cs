using System.Collections.Generic;
using Anaglyph.LaserTag.Player;
using UnityEngine;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Shares observations and separates approaches for the bots on the match authority.</summary>
	public sealed class BotSquad
	{
		public struct Sighting
		{
			public Bot observer;
			public Vector3 head, forecast;
			public float time;
		}

		/// <summary>Keeps direct sightings separate from inferred shot origins and audio cues.</summary>
		private sealed class Track
		{
			public readonly Dictionary<Bot, Sighting> personal = new();
			public readonly Queue<Sighting> pending = new(12);
			public Sighting shared = new() { time = float.NegativeInfinity };
			public Sighting fire = new() { time = float.NegativeInfinity };
			public float nextReport;
			public Vector3 previousHead, noise;
			public float sampled, heard = float.NegativeInfinity;
			public bool running, gunfire;
			public Bot focused, spotter;
			public float spotted;
			public float focusUntil;
			public BotLearning.Habits habits;
			public Vector3 victimPosition;
			public float hitTime = float.NegativeInfinity, hitRange;
			public Bot runner, anchor, suppressor, secondSuppressor;
			public float crossStarted, crossUntil;
			public Vector3 crossingThreat, departure;
			public bool arrived;

			public Sighting Confirmed(Bot self) =>
				personal.TryGetValue(self, out Sighting local) && local.time > shared.time ? local : shared;

			public Sighting KnownTo(Bot self)
			{
				Sighting sight = Confirmed(self);
				return fire.time > sight.time + 0.6f ? fire : sight;
			}

			public float LastContact => Mathf.Max(shared.time, fire.time);
		}

		private const float CommunicationDelay = 0.5f;
		private const float SuppressionMemory = 4;
		private readonly Dictionary<PlayerAvatar, Track> tracks = new();
		private readonly List<Bot> bots;
		private float nextSample;
		private int flightChecks;
		public bool LastAlive => bots.Count == 1;
		public BotMemory Memory { get; } = new();
		public bool WaitingForRespawn { get; private set; }
		public Bot FlagRunner { get; set; }

		public BotSquad(List<Bot> bots) => this.bots = bots;

		public void Clear()
		{
			Memory.Learning.ClearShots();
			tracks.Clear();
			WaitingForRespawn = false;
			FlagRunner = null;
			nextSample = 0;
		}

		public void Forget(PlayerAvatar player)
		{
			tracks.Remove(player);
		}

		private Track GetTrack(PlayerAvatar player)
		{
			if (!tracks.TryGetValue(player, out Track track))
			{
				track = new Track { habits = Memory.Learning.For(player) };
				tracks.Add(player, track);
			}
			return track;
		}

		public void ForgetObserver(Bot observer)
		{
			if (FlagRunner == observer) FlagRunner = null;
			foreach (Track track in tracks.Values) track.personal.Remove(observer);
		}

		public void Report(Bot observer, PlayerAvatar player, Vector3 head, Vector3 forecast)
		{
			Track track = GetTrack(player);
			Sighting sight = new() { observer = observer, head = head, forecast = forecast, time = Time.time };
			track.personal[observer] = sight;
			// Limit the whole squad to ten messages per second per opponent, preserving brief sightings.
			if (Time.time < track.nextReport) return;
			track.nextReport = Time.time + 0.1f;
			track.pending.Enqueue(sight);
		}

		private static void Share(Track track, Sighting sight)
		{
			float gap = sight.time - track.shared.time;
			if (gap >= 0.55f && gap < BotPrediction.MemorySeconds)
				track.habits.ObserveReturn((sight.head - track.shared.head).sqrMagnitude < 1.44f);

			float sinceHit = sight.time - track.hitTime;
			if (track.hitRange > 0 && sinceHit >= 1)
			{
				if (sinceHit < 3.5f)
					track.habits.ObservePush(Vector3.Distance(sight.head, track.victimPosition) < track.hitRange - 0.9f);
				track.hitRange = 0;
			}

			Bot observer = sight.observer;
			if (observer && observer.IsSpawned &&
			    (!track.spotter || track.spotter == observer || (!observer.IsFlanking && Time.time - track.spotted > 1)))
			{
				track.spotter = observer;
				track.spotted = Time.time;
			}
			track.shared = sight;
		}

		public void HearShot(PlayerAvatar player, Vector3 muzzle)
		{
			Track track = GetTrack(player);
			if (track.gunfire && Time.time - track.heard < 0.3f) return;
			foreach (Bot bot in bots)
			{
				if ((bot.Chest - muzzle).sqrMagnitude > 26 * 26) continue;
				if (!track.gunfire || Time.time - track.heard > 1.5f || (track.noise - muzzle).sqrMagnitude > 4)
				{
					Vector2 error = Random.insideUnitCircle * 1.1f;
					track.noise = muzzle + new Vector3(error.x, 0.2f, error.y);
				}
				track.gunfire = true;
				track.heard = Time.time;
				return;
			}
		}

		public void ObserveFlight(PlayerAvatar player, Ray ray, Vector3 start, Vector3 end)
		{
			if (flightChecks <= 0) return;
			Track track = GetTrack(player);
			Vector3 step = end - start;
			if (step.sqrMagnitude < 0.0001f) return;
			const float nearSquared = 1.2f * 1.2f;
			(Bot bot, Vector3 point, float distance) first = (null, default, float.PositiveInfinity);
			(Bot bot, Vector3 point, float distance) second = first;
			foreach (Bot bot in bots)
			{
				Vector3 center = bot.Chest;
				Vector3 closest = start + step * Mathf.Clamp01(Vector3.Dot(center - start, step) / step.sqrMagnitude);
				float distance = (center - closest).sqrMagnitude;
				if (distance >= second.distance || (distance > nearSquared &&
				    (Time.time - track.fire.time < 0.35f || !bot.InView(closest)))) continue;
				if (distance < first.distance)
				{
					second = first;
					first = (bot, closest, distance);
				}
				else second = (bot, closest, distance);
			}
			if (!first.bot) return;
			flightChecks--;
			if (!first.bot.CanDetectBullet(first.point, first.distance <= nearSquared))
			{
				if (!second.bot || flightChecks <= 0) return;
				flightChecks--;
				if (!second.bot.CanDetectBullet(second.point, second.distance <= nearSquared)) return;
				first = second;
			}
			if (first.distance <= nearSquared)
			{
				track.focused = first.bot;
				track.focusUntil = Mathf.Max(track.focusUntil, Time.time + 1.6f);
			}
			if (Time.time - track.fire.time < 0.35f) return;
			// Trace the observed direction back with uncertain range. Never follow the unseen shooter.
			float error = Mathf.Clamp(Vector3.Distance(first.point, ray.origin) * 0.08f, 0.25f, 1.5f);
			MarkFire(track, ray.GetPoint(Random.Range(-error, error)) + Vector3.up * 0.2f);
		}

		private static void MarkFire(Track track, Vector3 estimate)
		{
			track.fire = new Sighting { head = estimate, forecast = estimate, time = Time.time };
		}

		public void ReportHit(PlayerAvatar player, Bot victim, Vector3 direction)
		{
			Track track = GetTrack(player);
			if (direction.sqrMagnitude > 0.01f && Time.time - track.fire.time > 0.4f)
			{
				Vector3 point = victim.Chest;
				float range = track.gunfire && Time.time - track.heard < 1
					? Vector3.Distance(point, track.noise) : 6;
				MarkFire(track, point - direction.normalized * range + Vector3.up * 0.2f);
			}
			Sighting sight = track.Confirmed(victim);
			if (Time.time - sight.time < 0.5f && Time.time - track.hitTime > 3.5f)
			{
				track.victimPosition = victim.Chest;
				track.hitRange = Vector3.Distance(sight.head, track.victimPosition);
				track.hitTime = Time.time;
			}
			track.focused = victim;
			track.focusUntil = Time.time + 3;
		}

		public float ReturnBias(PlayerAvatar player) =>
			player && tracks.TryGetValue(player, out Track track) ? track.habits.ReturnBias : 0;

		public Vector3 ExpectedPush(PlayerAvatar player)
		{
			if (!player || !tracks.TryGetValue(player, out Track track) || Time.time - track.hitTime > 3.5f ||
			    Time.time - track.shared.time >= BotPrediction.MemorySeconds)
				return Vector3.zero;
			Vector3 direction = Vector3.ProjectOnPlane(track.victimPosition - track.shared.head, Vector3.up);
			return direction.normalized * Mathf.Max(0, track.habits.PushBias);
		}

		public float HoldBias(PlayerAvatar player) =>
			Mathf.Clamp(ReturnBias(player) + ExpectedPush(player).magnitude, -1, 1);

		public Vector3? LastThreat(Bot self, PlayerAvatar player)
		{
			if (!player || !tracks.TryGetValue(player, out Track track)) return null;
			Sighting sight = track.KnownTo(self);
			if (track.gunfire && track.heard > sight.time + 0.75f && Time.time - track.heard < 1.5f)
				return track.noise;
			return Time.time - sight.time < SuppressionMemory ? sight.head : null;
		}

		public void ReportLoss(Bot victim, PlayerAvatar player, Vector3 position, Vector3 approach, Vector3? cover) =>
			Memory.RememberLoss(position, approach, cover, LastThreat(victim, player));

		public bool TryThreat(Bot self, PlayerAvatar player, out Sighting sight)
		{
			sight = default;
			if (!player || !tracks.TryGetValue(player, out Track track)) return false;
			sight = track.KnownTo(self);
			return Time.time - sight.time < SuppressionMemory;
		}

		public Vector3? LastOpening(Bot self) =>
			tracks[self.Target].personal.TryGetValue(self, out Sighting local) && Time.time - local.time < 2.5f
				? local.head : null;

		public bool CanAssist(Bot self, PlayerAvatar player) =>
			player && tracks.TryGetValue(player, out Track track) && track.focused != self &&
			Time.time < track.focusUntil && Time.time - track.LastContact < SuppressionMemory;

		public bool HasPartner(Bot self)
		{
			foreach (Bot ally in bots)
				if (ally != self && ally.Target == self.Target) return true;
			return false;
		}

		public bool InEngagement(Bot self) =>
			self.Target && tracks.TryGetValue(self.Target, out Track track) &&
			Time.time - track.LastContact < 2.5f && HasPartner(self);

		private static bool Assigned(Bot bot, PlayerAvatar player) =>
			bot && bot.IsSpawned && bot.Target == player;

		private static bool Crossing(Track track, PlayerAvatar player) =>
			Time.time < track.crossUntil && Assigned(track.runner, player) &&
			(track.arrived || track.runner.IsCrossing) &&
			(track.shared.time < track.crossStarted || (track.shared.head - track.crossingThreat).sqrMagnitude < 6.25f);

		public bool CanCross(Bot self) => self.Target && tracks.TryGetValue(self.Target, out Track track) &&
			!Crossing(track, self.Target);

		private Bot FindAnchor(Bot runner, Vector3 departure, Vector3 destination, out float readiness)
		{
			Bot best = null;
			readiness = 0;
			foreach (Bot ally in bots)
			{
				if (ally == runner || !Assigned(ally, runner.Target)) continue;
				Vector3 station = ally.Reserved?.peek ?? ally.transform.position;
				if ((station - destination).sqrMagnitude < (station - departure).sqrMagnitude) continue;
				float value = ally.CoverReadiness;
				if (value <= readiness) continue;
				readiness = value;
				best = ally;
			}
			return best;
		}

		public float CrossingAdvantage(Bot self, Vector3 head, Vector3 opening, Vector3 destination)
		{
			FindAnchor(self, self.transform.position, destination, out float readiness);
			Vector3 across = Vector3.Cross(Vector3.up, opening - head).normalized;
			if (Vector3.Dot(destination - opening, across) < 0) across = -across;
			int balance = 0;
			foreach (Bot ally in bots)
			{
				if (ally == self || ally.Target != self.Target) continue;
				Vector3 stop = ally.IsFlanking ? ally.Reserved.Value.stop : ally.transform.position;
				float side = Vector3.Dot(stop - opening, across);
				if (side < -0.4f) balance++;
				if (side > 0.4f) balance--;
			}
			return readiness * 0.35f + Mathf.Clamp(balance, -3, 3) * 0.18f;
		}

		public void BeginCrossing(Bot runner, Vector3 head)
		{
			Track track = tracks[runner.Target];
			track.runner = runner;
			track.departure = runner.transform.position;
			track.anchor = FindAnchor(runner, track.departure, runner.Reserved.Value.stop, out _);
			track.arrived = false;
			track.crossingThreat = head;
			track.crossStarted = Time.time;
			track.crossUntil = Time.time + 4.5f;
		}

		public void EndCrossing(Bot runner, bool arrived)
		{
			if (!runner.Target || !tracks.TryGetValue(runner.Target, out Track track) || track.runner != runner) return;
			track.arrived = arrived;
			track.crossUntil = arrived ? Time.time + 3.5f : 0;
		}

		public bool WaitForCover(Bot runner) =>
			tracks.TryGetValue(runner.Target, out Track track) && track.runner == runner &&
			Assigned(track.anchor, runner.Target) && track.anchor.CoverReadiness > 0 && !track.anchor.RecentlyFired;

		public bool HoldAngle(Bot self) =>
			self.Target && tracks.TryGetValue(self.Target, out Track track) && Crossing(track, self.Target) &&
			Time.time - track.LastContact < SuppressionMemory &&
			(self == track.anchor || (track.arrived && self == track.runner && Assigned(track.anchor, self.Target)));

		private void AssignCoverFire(Track track, PlayerAvatar player)
		{
			Bot first = null;
			Bot second = null;
			float best = 0;
			float next = 0;
			int engaged = 0;
			if (Time.time - track.LastContact < SuppressionMemory)
			{
				foreach (Bot bot in bots)
				{
					if (!Assigned(bot, player) || bot == FlagRunner) continue;
					engaged++;
					float score = bot.CoverReadiness;
					if (score <= 0) continue;
					if (bot == track.suppressor || bot == track.secondSuppressor) score += 0.15f;
					if (bot == track.anchor && Crossing(track, player)) score += 1;
					if (score > best)
					{
						second = first;
						next = best;
						first = bot;
						best = score;
					}
					else if (score > next)
					{
						second = bot;
						next = score;
					}
				}
			}
			track.suppressor = engaged >= 2 ? first : null;
			track.secondSuppressor = engaged >= 4 ? second : null;
		}

		public bool IsSuppressing(Bot self) => self.Target && tracks.TryGetValue(self.Target, out Track track) &&
			(self == track.suppressor || self == track.secondSuppressor) &&
			Time.time - track.LastContact < SuppressionMemory && self.CoverReadiness > 0;

		public bool DrawingFire(Bot self, PlayerAvatar player) =>
			player && tracks.TryGetValue(player, out Track track) && track.focused == self && Time.time < track.focusUntil;

		public bool CanPush(Bot self)
		{
			int engaged = 0;
			int moving = 0;
			foreach (Bot bot in bots)
			{
				if (bot.Target != self.Target || bot == FlagRunner) continue;
				engaged++;
				if (bot.IsFlanking) moving++;
			}
			int support = engaged >= 4 ? 2 : 1;
			return engaged <= 1 || moving < Mathf.Min(3, engaged - support);
		}

		public bool TryFlankOrder(Bot self, out Vector3 head, out Vector3 front, out Vector3 side)
		{
			head = front = side = default;
			PlayerAvatar player = self.Target;
			if (!player || !tracks.TryGetValue(player, out Track track) || Time.time - track.LastContact >= SuppressionMemory ||
			    DrawingFire(self, player) || IsSuppressing(self) || HoldAngle(self)) return false;

			Bot anchor = track.suppressor;
			if (!Assigned(anchor, player)) anchor = CanAssist(self, player) ? track.focused : null;
			if ((!anchor || !anchor.IsSpawned) && Time.time - track.spotted < 1.5f) anchor = track.spotter;
			if (!anchor || anchor == self || !anchor.IsSpawned) return false;

			head = track.KnownTo(self).head;
			front = Vector3.ProjectOnPlane(anchor.transform.position - head, Vector3.up).normalized;
			if (front == Vector3.zero) return false;
			side = Vector3.Cross(front, Vector3.up);
			// Split the push around the firing line, accounting for routes already underway.
			int balance = 0;
			foreach (Bot ally in bots)
			{
				if (ally == self || ally.Target != player || !ally.IsFlanking) continue;
				balance += Vector3.Dot(ally.Reserved.Value.stop - head, side) < 0 ? -1 : 1;
			}
			if (balance > 0 || (balance == 0 && Vector3.Dot(self.transform.position - head, side) < 0))
				side = -side;
			return true;
		}

		public void Listen(byte team)
		{
			flightChecks = 6;
			foreach (Track track in tracks.Values)
				while (track.pending.TryPeek(out Sighting sight) && Time.time >= sight.time + CommunicationDelay)
					Share(track, track.pending.Dequeue());

			if (Time.time < nextSample) return;
			nextSample = Time.time + 0.2f;
			bool hasOpponents = false;
			bool anyAlive = false;
			bool anyInPlay = false;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!player.IsRoundParticipant || player.Team == team)
				{
					Forget(player);
					continue;
				}

				hasOpponents = true;
				anyAlive |= player.IsAlive;
				if (!player.CanInteract || (WaitingForRespawn && player.IsInFriendlyBase))
				{
					Forget(player);
					continue;
				}

				anyInPlay = true;
				Track track = GetTrack(player);
				AssignCoverFire(track, player);
				if (Crossing(track, player) && (!Assigned(track.anchor, player) || !track.anchor.RecentlyFired))
				{
					Vector3 farSide = track.runner.Reserved?.stop ?? track.runner.transform.position;
					Bot replacement = FindAnchor(track.runner, track.departure, farSide, out float readiness);
					if (!Assigned(track.anchor, player) || track.anchor.CoverReadiness == 0 ||
					    readiness > track.anchor.CoverReadiness) track.anchor = replacement;
				}
				Vector3 head = player.HeadTransform.position;
				float elapsed = Time.time - track.sampled;
				Vector3 step = head - track.previousHead;
				step.y = 0;
				bool running = track.sampled > 0 && elapsed > 0 && elapsed < 0.5f &&
				               step.magnitude >= 2 * elapsed && step.magnitude <= 6 * elapsed;
				if (running && track.running && Time.time - track.heard > (track.gunfire ? 1.5f : 0.8f))
				{
					Vector2 error = Random.insideUnitCircle * 1.3f;
					track.noise = new Vector3(head.x + error.x, head.y, head.z + error.y);
					track.gunfire = false;
					track.heard = Time.time;
				}
				track.running = running;
				track.previousHead = head;
				track.sampled = Time.time;
			}
			WaitingForRespawn = hasOpponents && (!anyAlive || (WaitingForRespawn && !anyInPlay));
		}

		public struct Contact
		{
			public PlayerAvatar player;
			public Vector3 head, forecast;
			public float time;
			public bool gunfire, noise;
		}

		public bool TryContact(Bot self, Vector3 eye, float after, out Contact contact)
		{
			contact = default;
			float best = float.NegativeInfinity;
			foreach (KeyValuePair<PlayerAvatar, Track> entry in tracks)
			{
				PlayerAvatar player = entry.Key;
				if (!player || !player.IsSpawned || !player.CanInteract || !player.IsRoundParticipant) continue;
				bool incoming = DrawingFire(self, player);
				if (self.IsFlanking && player != self.Target && !incoming) continue;

				Track track = entry.Value;
				Sighting sight = track.KnownTo(self);
				bool heard = track.heard > sight.time + 0.75f && Time.time - track.heard < 2 &&
				             (track.gunfire || (eye - track.noise).sqrMagnitude < 64);
				if (heard && !track.gunfire && self.Target && player != self.Target) continue;
				if (!incoming && player != self.Target && self.Target && !CanAssist(self, player) &&
				    Time.time - after < 1.25f) continue;
				float reported = heard ? track.heard : sight.time;
				if (reported <= after || Time.time - reported >= BotPrediction.MemorySeconds) continue;
				Vector3 point = heard ? track.noise : sight.head;
				float score = reported - Vector3.Distance(eye, point) * 0.1f;
				if (heard) score -= track.gunfire ? 0.5f : 1.5f;
				if (incoming) score += 6;
				else if (CanAssist(self, player)) score += 3;
				if (player == self.Target) score += 0.6f;
				if (score <= best) continue;
				best = score;
				contact.player = player;
				contact.head = point;
				contact.forecast = heard ? point : sight.forecast;
				contact.time = reported;
				contact.noise = heard;
				contact.gunfire = heard ? track.gunfire : sight.time == track.fire.time;
			}
			return contact.player != null;
		}

		// Route decisions use sightings. Only immediate collision avoidance can use an unseen body.
		public bool ClearOfPlayers(Bot self, Vector3 start, Vector3 end, float radius, bool immediate = false)
		{
			foreach (KeyValuePair<PlayerAvatar, Track> entry in tracks)
			{
				Sighting sight = entry.Value.KnownTo(self);
				if (Time.time - sight.time < BotPrediction.MemorySeconds &&
				    !PassesClear(start, end, sight.head, radius)) return false;
			}
			if (!immediate) return true;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
				if (player.IsRoundParticipant && player.CanInteract &&
				    !PassesClear(start, end, player.HeadCenter, 0.85f)) return false;
			return true;
		}

		public static bool PassesClear(Vector3 start, Vector3 end, Vector3 head, float radius)
		{
			Vector3 step = Vector3.ProjectOnPlane(end - start, Vector3.up);
			float along = Vector3.Dot(head - start, step);
			if (along <= 0) return true;
			float t = Mathf.Clamp01(along / step.sqrMagnitude);
			Vector3 offset = head - Vector3.Lerp(start, end, t);
			if (offset.y < 0 || offset.y > BotCover.StandingHeight + 0.6f) return true;
			return offset.x * offset.x + offset.z * offset.z >= radius * radius;
		}

		public float Spacing(Bot self, Vector3 point)
		{
			float nearest = float.PositiveInfinity;
			foreach (Bot ally in bots)
			{
				if (ally == self) continue;
				nearest = Mathf.Min(nearest, (ally.transform.position - point).sqrMagnitude);
				if (ally.Reserved is not BotCover.Position taken) continue;
				nearest = Mathf.Min(nearest, (taken.stop - point).sqrMagnitude);
				nearest = Mathf.Min(nearest, (taken.peek - point).sqrMagnitude);
			}
			return Mathf.Sqrt(nearest);
		}

		public bool Available(Bot self, BotCover.Position candidate) =>
			Spacing(self, candidate.stop) >= 1.8f &&
			(candidate.stop == candidate.peek || Spacing(self, candidate.peek) >= 1.8f);

		public Vector3 Flank(Bot self, Vector3 head)
		{
			if (TryFlankOrder(self, out _, out _, out Vector3 assigned)) return assigned;

			Vector3 from = Vector3.ProjectOnPlane(self.transform.position - head, Vector3.up).normalized;
			Vector3 side = Vector3.Cross(Vector3.up, from);
			float crowding = 0;
			bool supported = false;
			foreach (Bot ally in bots)
			{
				if (ally == self || ally.Target != self.Target) continue;
				Vector3 offset = (ally.Reserved?.peek ?? ally.transform.position) - head;
				offset.y = 0;
				if (Vector3.Dot(offset.normalized, from) < 0.45f) continue;
				supported = true;
				crowding += Vector3.Dot(offset, side);
			}
			if (!supported) return -side * self.PreferredSide;
			if (Mathf.Abs(crowding) < 0.1f) crowding = bots.IndexOf(self) % 2 == 0 ? 1 : -1;
			return -side * Mathf.Sign(crowding);
		}
	}
}
