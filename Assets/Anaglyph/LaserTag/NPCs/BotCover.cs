using Anaglyph.LaserTag.Walls;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.AI;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Finds firing positions and protected steps using the live scan and placed walls.</summary>
	public sealed class BotCover
	{
		// Dimensions in the unscaled Rocketbox rig, including the drop from idle to crouch.
		public const float StandingHeight = 1.824f;
		public const float EyeHeight = 1.68f;
		public const float GunHeight = 1.41f;
		public const float ChestHeight = 1.17f;
		public const float ClipDrop = 0.68f;
		public const float Duck = 0.86f;
		public static float ShoulderHeight(float depth) => GunHeight - depth * 0.8f;
		private const float LeanDistance = 0.62f;
		private const float ShoulderHalfWidth = 0.36f;
		public const float ExitSpacing = 0.85f;

		public struct Position
		{
			public Vector3 stop;
			public Vector3 peek;
			public Vector3 lean;
			public bool hasCover, retreatOnly;
			public float hideDepth, peekDepth;
			public bool concealed;
			public float score;
		}

		private const int Samples = 14;
		private readonly Position[] shortlist = new Position[3];
		private readonly Vector3[] corners = new Vector3[12];
		private Vector3[] objectiveCorners;
		private readonly RaycastHit[] surfaces = new RaycastHit[8];
		private static int scanMask, wallMask;
		public static int ObstacleMask => scanMask | wallMask;
		private readonly Bot self;
		private readonly float scale;
		private readonly float stepHeight;
		private readonly float travelRadius;
		private readonly BotSquad squad;
		private Vector3 flank;
		private NavMeshPath path = new();
		private NavMeshPath bestPath = new();
		private NavMeshPath crossingPath = new();
		private Vector3 origin, observer;
		private Vector3? otherThreat;
		private Vector3? guardBase;
		private float angle, bestDistance;
		private float probeOffset;
		private int sample, count;
		private bool urgent, needsShot;
		private Position best;
		private Vector3 exposedStop, hitStop;
		private float avoidUntil, avoidHitUntil;

		public void RejectHitSpot(Vector3 feet)
		{
			if (Time.time < avoidHitUntil && (feet - hitStop).sqrMagnitude >= 0.64f)
				RejectHide(hitStop);
			hitStop = feet;
			avoidHitUntil = Time.time + 4;
		}

		public bool UnsafeStop(Vector3 point) =>
			(Time.time < avoidHitUntil && (point - hitStop).sqrMagnitude < 0.64f) ||
			(Time.time < avoidUntil && (point - exposedStop).sqrMagnitude < 0.16f);

		public void RejectHide(Vector3 stop)
		{
			exposedStop = stop;
			avoidUntil = Time.time + 2;
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void InitializeLayers()
		{
			scanMask = LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName);
			wallMask = LayerMask.GetMask(WallPiece.SolidLayerName);
		}

		public BotCover(Bot self, BotSquad squad, NavMeshAgent agent)
		{
			this.self = self;
			scale = self.BodyScale;
			stepHeight = NavMesh.GetSettingsByID(agent.agentTypeID).agentClimb;
			travelRadius = agent.radius;
			this.squad = squad;
		}

		public void Begin(Vector3 origin, Vector3 observer, Vector3? otherThreat, bool urgent)
		{
			guardBase = null;
			this.urgent = urgent;
			needsShot = !urgent && (squad.InEngagement(self) || (self.Target && squad.LastAlive));
			this.origin = origin;
			this.observer = observer;
			this.otherThreat = otherThreat;
			flank = squad.Flank(self, observer);
			angle = Random.Range(0, 360f);
			probeOffset = Random.Range(-10f, 10f);
			sample = count = 0;
			best = new Position { score = float.NegativeInfinity };
		}

		public Vector3 BeginGuard(NavMeshAgent agent, Vector3 enemyBase)
		{
			// Watch the approach through the map, even when the base is around a bend.
			Vector3 approach = enemyBase;
			if (agent.CalculatePath(enemyBase, path) && path.status == NavMeshPathStatus.PathComplete)
			{
				int length = path.GetCornersNonAlloc(corners);
				if (length >= 2) approach = PointOnRoute(length, 5, out _);
			}
			Begin(self.transform.position, approach + Vector3.up * EyeHeight, null, false);
			guardBase = enemyBase;
			return observer;
		}

		public bool Advance(NavMeshAgent agent, Vector3 forecastHead, out Position result)
		{
			using AndroidTrace trace = new("BotCover.Advance");
			result = default;
			int budget = urgent || needsShot || guardBase.HasValue ? 2 : 1;
			while (sample < Samples && budget-- > 0)
			{
				Sample();
				sample++;
				if (urgent && count > 0 && shortlist[0].hasCover) break;
			}

			if (count > 0 && (sample == Samples || (urgent && shortlist[0].hasCover)))
			{
				Position next = shortlist[0];
				count--;
				for (int i = 0; i < count; i++) shortlist[i] = shortlist[i + 1];
				ScoreRoute(agent, next, forecastHead);
			}
			bool escape = urgent && best.concealed && bestDistance < 3 &&
			              Range(best.stop, observer) >= 3.5f &&
			              (!otherThreat.HasValue || Hidden(best.stop, otherThreat.Value));
			if (escape && sample < 3 &&
			    (squad.Memory.Familiarity(best.stop) > 0.5f || squad.Memory.Risk(best.peek, out _) > 0.3f))
				return false;
			if (!escape && (sample < Samples || count > 0)) return false;

			if (best.score > float.NegativeInfinity && squad.Available(self, best) &&
			    CanStand(best.stop) && (AtStop(best) || SetRoute(agent, bestPath)))
			{
				if (best.hasCover) FitHide(ref best, observer);
				result = best;
			}
			else
				result.score = float.NegativeInfinity;
			return true;
		}

		public static float Range(Vector3 feet, Vector3 threat) =>
			Vector3.ProjectOnPlane(feet - threat, Vector3.up).magnitude;

		public static float RangeCost(float range)
		{
			float near = Mathf.Max(0, 5 - range);
			return near * near * 1.65f + Mathf.Max(0, range - 7) * 0.35f;
		}

		// Prefer one oblique run to a destination, even when walking straight in would be shorter.
		public static float DirectApproachCost(Vector3 start, Vector3 end, Vector3 head)
		{
			Vector3 step = Vector3.ProjectOnPlane(end - start, Vector3.up);
			Vector3 toward = Vector3.ProjectOnPlane(head - start, Vector3.up).normalized;
			float forward = Vector3.Dot(step, toward);
			float sideways = Mathf.Abs(Vector3.Dot(step, Vector3.Cross(Vector3.up, toward)));
			return Mathf.Clamp(forward - sideways * 1.5f, 0, 4) * 3;
		}

		public float RouteRisk(Vector3 start, Vector3 end)
		{
			float risk = squad.Memory.Risk(end, out Vector3? shooter);
			if (shooter.HasValue && !Clear(shooter.Value, end + Vector3.up * (ChestHeight * scale)))
				risk *= 0.4f;
			risk = Mathf.Max(risk, squad.Memory.Risk((start + end) * 0.5f, out _) * 0.8f);
			return risk - squad.Memory.Learning.PositionBias(end) * 0.6f;
		}

		// On a short map the exit may already be inside the usual standoff distance.
		public static float PatrolClearance(float range, bool leavingBase) =>
			Mathf.Min(3, leavingBase ? range * 0.5f : range);

		public bool TryPatrol(NavMeshAgent agent, NavMeshPath route, Vector3 goal, bool leavingBase,
			out Position result, out float travelDistance)
		{
			using AndroidTrace trace = new("BotCover.TryPatrol");
			result = default;
			travelDistance = 0;
			// A partial path can guide patrol probes. Each chosen stop still needs a complete route.
			if (!agent.CalculatePath(goal, route) || route.status == NavMeshPathStatus.PathInvalid) return false;
			int length = route.GetCornersNonAlloc(corners);
			if (length < 2) return false;

			Vector3 start = self.transform.position;
			float minimumRange = PatrolClearance(Range(start, goal), leavingBase);
			float stride = Mathf.Lerp(5.2f, 2.6f, self.Caution) * Random.Range(0.85f, 1.15f);
			Vector3 threat = goal + Vector3.up * EyeHeight;
			Position first = new() { score = float.NegativeInfinity };
			Position second = first;
			// Center each group of probes on the actual route, even around a blind bend.
			for (int i = 0; i < 6; i++)
			{
				float along = i < 3 ? stride : stride * 0.55f;
				Vector3 center = PointOnRoute(length, along, out Vector3 forward);
				Vector3 point = center;
				int side = i % 3 == 0 ? 0 : i % 3 == 1 ? self.PreferredSide : -self.PreferredSide;
				if (side != 0)
				{
					Vector3 right = Vector3.Cross(Vector3.up, forward).normalized;
					float width = Mathf.Min(Vector3.Distance(start, center) * 0.75f, Random.Range(1.1f, 2.7f));
					point += right * (side * width);
					if (i >= 3 && NavMesh.Raycast(center, point, out NavMeshHit edge, NavMesh.AllAreas))
					{
						if (!float.IsFinite(edge.distance) || edge.distance < 0.45f) continue;
						point = Vector3.MoveTowards(edge.position, center, 0.25f);
					}
				}
				if (!TrySample(center, point, 0.45f, out NavMeshHit hit)) continue;
				point = hit.position;
				float travel = Vector3.Distance(start, point);
				float spacing = squad.Spacing(self, point);
				if (travel < 0.9f || UnsafeStop(point) || spacing < (leavingBase ? ExitSpacing : 1.8f) || !CanStand(point)) continue;
				if (Range(point, goal) < minimumRange) continue;
				float risk = RouteRisk(start, point);
				Vector3 watch = Vector3.MoveTowards(point + Vector3.up * (EyeHeight * scale), threat, 2.5f);
				bool protectedStop = Hidden(point, watch);
				float score = Random.Range(0f, 1.5f) - risk * 7 - squad.Memory.Familiarity(point) * 5;
				score -= RangeCost(Range(point, goal)) * 0.45f;
				score -= Mathf.Max(0, 1.8f - spacing) * 5;
				if (protectedStop) score += 3 + 3 * self.Caution;
				if (side == self.PreferredSide) score += 1.5f;
				if (i < 3) score += 1.5f;
				Rank(ref first, ref second, new Position
				{
					stop = point, peek = point, hasCover = protectedStop, score = score
				});
			}

			result.score = float.NegativeInfinity;
			for (int i = 0; i < 2; i++)
			{
				Position candidate = i == 0 ? first : second;
				if (candidate.score <= result.score) break;
				if (!TryRoute(agent, candidate.stop, out int count, out float distance) || distance > stride + 3) continue;
				candidate.score -= squad.Memory.Risk(PointOnRoute(count, distance * 0.5f, out _), out _) * 5;
				candidate.score -= (distance - Vector3.Distance(start, candidate.stop)) * 0.5f;
				if (candidate.score <= result.score) continue;
				result = candidate;
				travelDistance = distance;
				(bestPath, path) = (path, bestPath);
			}
			return !float.IsNegativeInfinity(result.score) && agent.SetPath(bestPath);
		}

		public bool TryEscape(NavMeshAgent agent, Vector3? threat, Vector3? secondThreat,
			Vector3 blockedDirection, out Position result)
		{
			using AndroidTrace trace = new("BotCover.TryEscape");
			Vector3 start = self.transform.position;
			Vector3 back = threat.HasValue ? Vector3.ProjectOnPlane(start - threat.Value, Vector3.up).normalized : Vector3.zero;
			if (back == Vector3.zero) back = -self.transform.forward;
			Vector3 side = Vector3.Cross(Vector3.up, back);
			Position first = new() { score = float.NegativeInfinity };
			Position second = first;
			float offset = Random.Range(-12f, 12f);

			// Try both short steps along cover, then longer exits in every direction.
			for (int i = 0; i < 10; i++)
			{
				if (i >= 2 && first.concealed && !UnsafeStop(first.stop) && !secondThreat.HasValue) break;
				Vector3 step = i < 2 ? side * (i == 0 ? 1.15f : -1.15f) :
					Quaternion.Euler(0, offset + (i - 2) * 45, 0) * back * Random.Range(2.4f, 3.6f);
				Vector3 point = start + step;
				if (agent.Raycast(point, out NavMeshHit edge))
				{
					if (edge.distance < 0.65f) continue;
					point = float.IsFinite(edge.distance) ? Vector3.MoveTowards(edge.position, start, 0.15f) :
						start + step.normalized * 1.2f;
				}
				if (!TrySample(start, point, 0.4f, out NavMeshHit hit)) continue;
				point = hit.position;
				Vector3 travel = point - start;
				float distance = travel.magnitude;
				if (distance < 0.45f || Vector3.Dot(travel.normalized, blockedDirection) > 0.82f ||
				    NavMesh.Raycast(start, point, out _, NavMesh.AllAreas) ||
				    !squad.ClearOfPlayers(self, start, point, 1.35f, true)) continue;
				float spacing = squad.Spacing(self, point);
				if (spacing < 0.95f || !CanStand(point) || !CanTraverse(start, point)) continue;

				bool sheltered = threat.HasValue && Sheltered(point, threat.Value);
				bool hidden = sheltered && Hidden(point, threat.Value);
				float score = hidden ? 30 : sheltered ? 14 : 0;
				if (secondThreat.HasValue && !Sheltered(point, secondThreat.Value)) score -= 12;
				score += Vector3.Dot(travel, back) * 1.5f + Mathf.Abs(Vector3.Dot(travel, side));
				score += Mathf.Min(spacing, 2) + Random.value;
				if (hidden) score -= distance * 2;
				if (UnsafeStop(point)) score -= 50;
				Rank(ref first, ref second, new Position
				{
					stop = point, peek = point, hasCover = sheltered, concealed = hidden,
					retreatOnly = true, hideDepth = Duck, score = score
				});
			}

			for (int i = 0; i < 2; i++)
			{
				Position candidate = i == 0 ? first : second;
				if (float.IsNegativeInfinity(candidate.score)) break;
				if (!TryRoute(agent, candidate.stop, out _, out float distance) ||
				    distance > Vector3.Distance(start, candidate.stop) + 0.4f || !agent.SetPath(path)) continue;
				result = candidate;
				return true;
			}
			result = new Position { stop = start, peek = start };
			return false;
		}

		private static void Rank(ref Position first, ref Position second, Position candidate)
		{
			if (candidate.score <= second.score) return;
			if (candidate.score > first.score)
			{
				second = first;
				first = candidate;
			}
			else second = candidate;
		}

		private Vector3 PointOnRoute(int length, float distance, out Vector3 forward)
		{
			int segment = 1;
			float span = Vector3.Distance(corners[0], corners[1]);
			while (segment < length - 1 && distance > span)
			{
				distance -= span;
				segment++;
				span = Vector3.Distance(corners[segment - 1], corners[segment]);
			}
			forward = corners[segment] - corners[segment - 1];
			return Vector3.MoveTowards(corners[segment - 1], corners[segment], distance);
		}

		// Probe along the corridor, including the hidden side of a doorway where a firing-point search ends.
		public bool TryCross(NavMeshAgent agent, Vector3 head, Vector3 preferred, out Position result)
		{
			using AndroidTrace trace = new("BotCover.TryCross");
			result = default;
			if (!squad.CanCross(self)) return false;
			float bestScore = float.NegativeInfinity;
			Vector3 start = self.transform.position;
			Vector3 away = Vector3.ProjectOnPlane(start - head, Vector3.up).normalized;
			Vector3 across = Vector3.Cross(away, Vector3.up);
			if (NavMesh.FindClosestEdge(start, out NavMeshHit edge, NavMesh.AllAreas))
			{
				Vector3 tangent = Vector3.Cross(edge.normal, Vector3.up).normalized;
				if (Mathf.Abs(Vector3.Dot(tangent, across)) > 0.7f) across = tangent;
			}
			if (Vector3.Dot(across, preferred) < 0) across = -across;

			bool inOpening = Clear(head, SightPoint(start, Vector3.up, 0, head));
			for (int sign = 1; sign >= -1; sign -= 2)
			{
				Vector3 direction = across * sign;
				Vector3 open = start;
				Vector3 firstOpen = start;
				int exposed = 0;
				const float stride = 0.65f;
				for (int i = 1; i <= 9; i++)
				{
					Vector3 probe = start + direction * (i * stride);
					if (!NavMesh.SamplePosition(probe, out NavMeshHit hit, 0.4f, NavMesh.AllAreas) ||
					    NavMesh.Raycast(start, hit.position, out _, NavMesh.AllAreas)) break;
					Vector3 point = hit.position;
					if (Clear(head, SightPoint(point, Vector3.up, 0, head)))
					{
						if (!inOpening && exposed == 0) firstOpen = point;
						if (++exposed * stride > Bot.CoverSpeed * 1.35f) break;
						open = point;
						continue;
					}
					if ((!inOpening && exposed == 0) || i < 2 || !Hidden(point, head)) continue;
					if (Range(point, head) < Mathf.Min(3.5f, Range(start, head)) ||
					    Vector3.Angle(away, Vector3.ProjectOnPlane(point - head, Vector3.up)) < 15) continue;
					float advantage = squad.CrossingAdvantage(self, head, (firstOpen + open) * 0.5f, point);
					if (UnsafeStop(point) ||
					    squad.Memory.Familiarity(point) > 0.75f + advantage * 0.3f || RouteRisk(start, point) > 0.75f ||
					    Vector3.Distance(open, point) > 1.6f || !squad.ClearOfPlayers(self, start, point, 1.8f) ||
					    !CanStand(point) || !CanStand(open) || !CanTraverse(start, point)) break;
					Position crossing = FindEdge(point, open, head);
					if (crossing.retreatOnly || UnsafeStop(crossing.peek) || !squad.Available(self, crossing)) break;
					crossing.peekDepth = FitPeek(crossing, head);
					Vector3 up = (Vector3.up * EyeHeight + crossing.lean).normalized;
					if (BodyVisible(crossing.peek, up, crossing.peekDepth, head)) break;
					if (!TryRoute(agent, point, out int length, out float distance, 1.8f) ||
					    distance > Vector3.Distance(start, point) + 0.25f) break;
					float exposure = ExposureSeconds(agent, length, distance, head);
					if (exposure > Mathf.Clamp(1.05f + advantage * 0.5f, 0.75f, 1.35f)) break;
					float score = advantage - 0.45f * exposure + (sign > 0 ? 0.1f : 0);
					if (score < -0.5f) break;
					if (score <= bestScore) break;
					bestScore = score;
					crossing.concealed = true;
					result = crossing;
					(crossingPath, path) = (path, crossingPath);
					break;
				}
			}
			if (float.IsNegativeInfinity(bestScore) || !agent.SetPath(crossingPath)) return false;
			FitHide(ref result, head);
			return true;
		}

		public bool TryFlank(NavMeshAgent agent, Vector3 head, Vector3 front, Vector3 side, bool advance,
			out Position result, bool requireCover = false)
		{
			using AndroidTrace trace = new("BotCover.TryFlank");
			result = default;
			Vector3 start = self.transform.position;
			Vector3 center = TryFloorBelow(head, out Vector3 floor) ? floor : head;
			Vector3 from = Vector3.ProjectOnPlane(start - center, Vector3.up);
			float startAngle = Vector3.Angle(from, front);
			if (from.sqrMagnitude < 2.25f) return false;
			if (TryCross(agent, head, side, out result)) return true;
			if (startAngle >= 70)
			{
				if (!advance) return false;
				front = from.normalized;
				side = Vector3.Cross(front, Vector3.up);
				startAngle = 0;
			}

			// Across a large room, aim for a wider arc reachable in a single sprint.
			float range = from.magnitude;
			float wideAngle = Mathf.Asin(Mathf.Min(0.75f, 10 / range));
			float wideRadius = range * Mathf.Cos(wideAngle);
			wideAngle += startAngle * Mathf.Deg2Rad;
			float minimumOffset = requireCover ? 1.25f : 2;
			float angleValue = 0.07f + squad.Memory.Learning.FlankAdvantage() * 0.045f;
			Position first = new() { score = float.NegativeInfinity };
			Position second = first;
			for (int i = 0; i < 8; i++)
			{
				float radius = i % 2 == 0 ? 5.6f : 3.8f;
				float radians;
				if (range > 10 && i >= 4)
				{
					radians = i < 6 ? wideAngle : -wideAngle;
					radius = i % 2 == 0 ? wideRadius : wideRadius - 2;
				}
				else radians = (i / 2) switch
				{
					0 => 75 * Mathf.Deg2Rad,
					1 => -75 * Mathf.Deg2Rad,
					2 => 105 * Mathf.Deg2Rad,
					_ => 48 * Mathf.Deg2Rad
				};
				Vector3 point = center + (front * Mathf.Cos(radians) + side * Mathf.Sin(radians)) * radius;
				if (i % 2 == 0) point.y = start.y;
				if (advance && i >= 6)
				{
					Vector3 across = Vector3.Cross(from.normalized, Vector3.up);
					if (Vector3.Dot(across, side) < 0) across = -across;
					float closingDistance = Mathf.Clamp(range - 5, 0, 4);
					point = Vector3.MoveTowards(start, center, closingDistance) + across * (i == 6 ? 2.6f : -2.6f);
				}
				if (!TrySample(start, point, 1.25f, out NavMeshHit hit)) continue;
				point = hit.position;
				float travel = Vector3.Distance(start, point);
				Vector3 offset = Vector3.ProjectOnPlane(point - center, Vector3.up);
				float gain = Vector3.Angle(offset, front) - startAngle;
				float progress = range - offset.magnitude;
				bool closing = advance && progress >= 1.5f && offset.magnitude >= 4;
				if ((!closing && (gain < 20 || Mathf.Abs(Vector3.Dot(offset, side)) < minimumOffset)) ||
				    offset.sqrMagnitude < 4 || travel < minimumOffset || travel > 12 ||
				    UnsafeStop(point) || squad.Spacing(self, point) < 1.8f || !CanStand(point)) continue;
				bool canShoot = CanShoot(point, Vector3.zero, head);
				bool protectedStop = Hidden(point, head);
				if (requireCover && !protectedStop) continue;
				if (!canShoot && protectedStop)
				{
					Vector3 across = Vector3.Cross(Vector3.up, offset).normalized;
					canShoot = CanPeek(point, across * LeanDistance, head) || CanPeek(point, -across * LeanDistance, head);
				}
				if (!canShoot && (!closing || !protectedStop)) continue;
				if (!protectedStop && offset.magnitude < Mathf.Min(5, range)) continue;

				float score = gain * angleValue - travel * 0.45f - RangeCost(offset.magnitude);
				score -= RouteRisk(start, point) * 5 + squad.Memory.Familiarity(point) * 2;
				score -= DirectApproachCost(start, point, head);
				if (Vector3.Dot(offset, side) < 0) score -= 7;
				if (!canShoot) score -= 15;
				else if (protectedStop) score += 9;
				else if (offset.magnitude < 3.5f) continue;
				Rank(ref first, ref second, new Position { stop = point, peek = point, score = score });
			}

			result.score = float.NegativeInfinity;
			for (int i = 0; i < 2; i++)
			{
				Position candidate = i == 0 ? first : second;
				if (candidate.score <= result.score) break;
				if (!TryRoute(agent, candidate.stop, out int length, out float distance, 1.8f) ||
				    distance > 13 || distance > Vector3.Distance(start, candidate.stop) * 1.65f + 1) continue;
				bool clear = true;
				for (int j = 1; j < length - 1; j++)
				{
					if (CanPass(corners[j])) continue;
					clear = false;
					break;
				}
				if (!clear) continue;
				float exposure = ExposureSeconds(agent, length, distance, head);
				candidate.score -= Mathf.Max(0, exposure - 1) * 8;
				if (candidate.score <= result.score) continue;
				result = candidate;
				(bestPath, path) = (path, bestPath);
			}
			return !float.IsNegativeInfinity(result.score) && agent.SetPath(bestPath);
		}

		public bool HasSupport(Vector3 feet) => HasFloor(feet, Mathf.Max(0.25f, stepHeight));

		// A wall top can stop a shot but never supplies floor support.
		public static bool HasFloor(Vector3 feet, float tolerance = 0.25f) =>
			Physics.Raycast(feet + Vector3.up * tolerance, Vector3.down, tolerance * 2, scanMask,
				QueryTriggerInteraction.Ignore);

		public static bool TryFloorBelow(Vector3 source, out Vector3 floor)
		{
			floor = default;
			if (!Physics.Raycast(source, Vector3.down, out RaycastHit surface, Mathf.Infinity, scanMask,
				    QueryTriggerInteraction.Ignore) ||
			    !NavMesh.SamplePosition(surface.point, out NavMeshHit hit, 0.5f, NavMesh.AllAreas) ||
			    hit.position.y >= source.y || !HasFloor(hit.position)) return false;
			floor = hit.position;
			return true;
		}

		public bool TrySample(Vector3 start, Vector3 point, float radius, out NavMeshHit hit)
		{
			if (NavMesh.SamplePosition(point, out hit, radius, NavMesh.AllAreas)) return true;

			// A horizontal offset on stairs can miss the NavMesh. Probe the scanned column
			// over the length of the move while keeping the lateral snap local.
			float span = Vector3.Distance(start, point) + radius;
			int count = Physics.RaycastNonAlloc(point + Vector3.up * span, Vector3.down, surfaces,
				span * 2, scanMask, QueryTriggerInteraction.Ignore);
			float nearest = float.PositiveInfinity;
			Vector3 closest = default;
			for (int i = 0; i < count; i++)
			{
				Vector3 surface = surfaces[i].point;
				float distance = Mathf.Abs(surface.y - point.y);
				if (distance >= nearest || surfaces[i].normal.y <= 0) continue;
				closest = surface;
				nearest = distance;
			}
			return nearest < float.PositiveInfinity && NavMesh.SamplePosition(closest, out hit, radius, NavMesh.AllAreas);
		}

		public bool CanStand(Vector3 feet) => FitsAt(feet, StandingHeight * scale);

		private bool CanPass(Vector3 feet) => FitsAt(feet, StandingHeight * scale, travelRadius);

		public static bool FitsAt(Vector3 feet, float height = 1.76f, float radius = 0.21f) =>
			HasFloor(feet) &&
			!Physics.CheckCapsule(feet + Vector3.up * (radius + 0.11f), feet + Vector3.up * (height - radius),
				radius, scanMask, QueryTriggerInteraction.Ignore) &&
			!Physics.CheckCapsule(feet + Vector3.up * (radius - 0.03f), feet + Vector3.up * (height - radius),
				radius, wallMask, QueryTriggerInteraction.Ignore);

		// A wall scanned from just one side can have triangles facing only that way.
		public bool Clear(Vector3 from, Vector3 to) =>
			!Physics.Linecast(from, to, ObstacleMask, QueryTriggerInteraction.Ignore) &&
			!Physics.Linecast(to, from, ObstacleMask, QueryTriggerInteraction.Ignore);

		public bool CanTraverse(Vector3 from, Vector3 to) => CanTraverse(from, to, StandingHeight * scale);

		public bool CanTraverse(Vector3 from, Vector3 to, float height)
		{
			Vector3 step = to - from;
			float top = Mathf.Max(travelRadius, height - travelRadius);
			float bottom = Mathf.Min(stepHeight + travelRadius, top);
			return !Physics.CapsuleCast(from + Vector3.up * bottom, from + Vector3.up * top,
				       travelRadius, step, step.magnitude, scanMask, QueryTriggerInteraction.Ignore) &&
			       !CrossesWall(from, to, height);
		}

		// The scan allows stairs. Placed walls block even below the agent's step height.
		private bool CrossesWall(Vector3 from, Vector3 to, float height)
		{
			Vector3 step = to - from;
			float top = Mathf.Max(travelRadius, height - travelRadius);
			return Physics.CapsuleCast(from + Vector3.up * travelRadius, from + Vector3.up * top,
				travelRadius, step, step.magnitude, wallMask, QueryTriggerInteraction.Ignore);
		}

		public bool BodyVisible(Vector3 feet, Vector3 up, float depth, Vector3 eye) =>
			Clear(eye, feet + up * (ChestHeight - depth * 0.7f) * scale) ||
			Clear(eye, feet + up * (0.82f - depth * 0.55f) * scale);

		private bool Hidden(Vector3 stop, Vector3 eye, float depth = Duck)
		{
			Vector3 forward = Vector3.ProjectOnPlane(eye - stop, Vector3.up).normalized;
			Vector3 side = Vector3.Cross(Vector3.up, forward) * scale;
			Vector3 head = SightPoint(stop, Vector3.up, depth, eye);
			Vector3 shoulders = stop + Vector3.up * ((ShoulderHeight(depth) + 0.06f) * scale);
			Vector3 hips = stop + Vector3.up * ((0.82f - depth * 0.55f) * scale);
			return !Clear(eye, head + Vector3.up * (0.19f * scale)) &&
			       !Clear(eye, head + side * 0.22f) && !Clear(eye, head - side * 0.22f) &&
			       !Clear(eye, shoulders + side * ShoulderHalfWidth) && !Clear(eye, shoulders - side * ShoulderHalfWidth) &&
			       !Clear(eye, hips + side * 0.23f) && !Clear(eye, hips - side * 0.23f) &&
			       !Clear(eye, head) && !BodyVisible(stop, Vector3.up, depth, eye);
		}

		private Vector3 SightPoint(Vector3 feet, Vector3 up, float depth, Vector3 target)
		{
			Vector3 forward = Vector3.ProjectOnPlane(target - feet, Vector3.up).normalized;
			float offset = Mathf.Lerp(0.1f, 0.21f, depth / ClipDrop);
			return feet + (up * (EyeHeight - depth) + forward * offset) * scale;
		}

		public bool FullyHidden(Vector3 stop, Vector3 eye, BotPose pose, float depth)
		{
			if (!Hidden(stop, eye, depth) || Clear(eye, pose.Eyes) ||
			    Clear(eye, pose.Eyes + Vector3.up * (0.15f * scale))) return false;

			// The rig reports the arm joints, inside the shoulder boxes.
			Vector3 left = pose.LeftShoulder;
			Vector3 right = pose.RightShoulder;
			Vector3 rim = (right - left).normalized * (0.1f * scale);
			return !Clear(eye, left - rim) && !Clear(eye, right + rim);
		}

		private void FitHide(ref Position position, Vector3 head)
		{
			position.hideDepth = Duck;
			if (!position.concealed) return;
			if (Hidden(position.stop, head, 0))
			{
				position.hideDepth = 0;
				return;
			}
			float visible = 0;
			for (int i = 0; i < 3; i++)
			{
				float depth = (position.hideDepth + visible) * 0.5f;
				if (Hidden(position.stop, head, depth)) position.hideDepth = depth;
				else visible = depth;
			}
		}

		public bool Sheltered(Vector3 stop, Vector3 eye) => !BodyVisible(stop, Vector3.up, Duck, eye);

		public Vector3 SuppressionPoint(Vector3 eye, Vector3 last, Vector3 forecast, bool pushing)
		{
			// Follow observed motion to the visible side of a corner.
			if (Clear(eye, last))
			{
				if ((forecast - last).sqrMagnitude < 0.04f) return last;
				if (Clear(eye, forecast)) return pushing ? Vector3.MoveTowards(last, forecast, 0.8f) : last;
				Vector3 open = last;
				Vector3 blocked = forecast;
				for (int i = 0; i < 3; i++)
				{
					Vector3 middle = (open + blocked) * 0.5f;
					if (Clear(eye, middle)) open = middle;
					else blocked = middle;
				}
				return Vector3.MoveTowards(open, last, 0.12f);
			}

			// A teammate may have seen the player from a different angle.
			if (Clear(eye, forecast) && Clear(last, forecast)) return forecast;
			Vector3 side = Vector3.Cross(Vector3.up, last - eye).normalized * 0.48f;
			if (Vector3.Dot(side, forecast - last) < 0) side = -side;
			if (Clear(eye, last + side) && Clear(last, last + side)) return last + side;
			if (Clear(eye, last - side) && Clear(last, last - side)) return last - side;
			Vector3 above = last + Vector3.up * 0.32f;
			if (Clear(eye, above) && Clear(last, above)) return above;
			return last;
		}

		public bool TryReach(Vector3 shoulder, Vector3 target, Vector3 preferredSide, out Vector3 reach)
		{
			Vector3 side = Vector3.Cross(Vector3.up, target - shoulder).normalized;
			if (side == Vector3.zero) side = self.transform.right;
			if (Vector3.Dot(preferredSide, side) < 0) side = -side;
			float width = preferredSide == Vector3.zero ? 0.14f : 0.23f;
			reach = side * width + Vector3.up * 0.09f;
			if (ClearShot(shoulder, reach, target)) return true;
			reach = Vector3.up * 0.23f + side * 0.08f;
			if (ClearShot(shoulder, reach, target)) return true;
			reach = -side * 0.22f + Vector3.up * 0.1f;
			return ClearShot(shoulder, reach, target);
		}

		public bool ClearShot(Vector3 shoulder, Vector3 reach, Vector3 target) =>
			Clear(shoulder, shoulder + reach) && Clear(shoulder + reach, target);

		private bool CanShoot(Vector3 point, Vector3 lean, Vector3 target, float depth = 0)
		{
			Vector3 up = (Vector3.up * EyeHeight + lean).normalized;
			Vector3 eyes = SightPoint(point, up, depth, target);
			return Clear(point + up * (EyeHeight - depth) * scale, eyes) && Clear(eyes, target) &&
			       TryReach(point + up * ShoulderHeight(depth) * scale, target, lean, out _);
		}

		private bool CanPeek(Vector3 feet, Vector3 lean, Vector3 target, float depth = 0)
		{
			if (lean == Vector3.zero) return CanShoot(feet, lean, target, depth);
			Vector3 up = (Vector3.up * EyeHeight + lean).normalized;
			Vector3 top = feet + up * ((StandingHeight - 0.2f - depth) * scale);
			return !Physics.CheckCapsule(feet + up * (0.32f * scale), top, 0.2f * scale, ObstacleMask,
				       QueryTriggerInteraction.Ignore) && CanShoot(feet, lean, target, depth);
		}

		public bool StillUseful(Position plan, Vector3 head) =>
			(plan.concealed ? Hidden(plan.stop, head) : Sheltered(plan.stop, head)) &&
			(plan.retreatOnly || CanPeek(plan.peek, plan.lean, head, plan.peekDepth)) &&
			CanStand(plan.stop) && (plan.stop == plan.peek ||
			(CanStand(plan.peek) && !NavMesh.Raycast(plan.stop, plan.peek, out _, NavMesh.AllAreas) &&
			 CanTraverse(plan.stop, plan.peek)));

		public bool ExpectFlank(Position plan, Vector3 head, Vector3 forecastHead) =>
			(head - observer).sqrMagnitude > 1 && (forecastHead - head).sqrMagnitude > 0.36f &&
			!Sheltered(plan.stop, forecastHead);

		private void Sample()
		{
			Vector3 direction = Quaternion.Euler(0, angle + sample * 137.5f, 0) * Vector3.forward;
			if (sample >= 10 && flank != Vector3.zero)
				direction = Quaternion.Euler(0, Random.Range(-40f, 40f), 0) * flank;
			Vector3 point = sample == 0 ? origin : origin + direction * Random.Range(1.2f, 5f);
			if (guardBase.HasValue && sample >= 12) point = origin + direction * Random.Range(5f, 7.5f);
			// Probe the near side of obstructions. A NavMesh boundary alone offers no cover.
			if (sample is 10 or 11 && Range(origin, observer) < 5)
			{
				Vector3 back = Vector3.ProjectOnPlane(origin - observer, Vector3.up).normalized;
				point = origin + back * 2 + flank * (sample == 10 ? 1.4f : -1.4f);
			}
			else if (urgent && sample is >= 1 and <= 4)
			{
				Vector3 lateral = Vector3.Cross(Vector3.up, observer - origin).normalized;
				if (Vector3.Dot(flank, lateral) < 0) lateral = -lateral;
				point = origin + lateral * (sample % 2 == 1 ? 1 : -1) *
				        (sample <= 2 ? Random.Range(0.7f, 1.15f) : Random.Range(1.55f, 2.15f));
			}
			else if (sample is > 0 and <= 9)
			{
				Vector3 forward = Vector3.ProjectOnPlane(observer - origin, Vector3.up).normalized;
				float yaw = (sample - (urgent ? 7 : 5)) * (urgent ? 28 : 19) + probeOffset;
				Vector3 probe = Quaternion.Euler(0, yaw, 0) * forward;
				if (NavMesh.Raycast(origin, origin + probe * 5, out NavMeshHit edge, NavMesh.AllAreas) &&
				    float.IsFinite(edge.distance) && edge.distance > 0.45f)
					point = Vector3.MoveTowards(edge.position, origin, 0.23f);
			}
			if (!TrySample(origin, point, 0.85f, out NavMeshHit hit)) return;
			point = hit.position;
			if (sample > 0 && ((point - origin).sqrMagnitude < 0.04f || Range(point, observer) < 1.8f)) return;
			if (!CanStand(point)) return;

			bool exposed = CanShoot(point, Vector3.zero, observer);
			bool sheltered = Sheltered(point, observer);
			if (exposed && sheltered)
			{
				Consider(new Position { stop = point, peek = point, hasCover = true });
				if (Hidden(point, observer)) return;
			}
			if (!exposed && !sheltered) return;

			Vector3 side = Vector3.Cross(Vector3.up, observer - point).normalized * Random.Range(0.68f, 1.35f);
			if (Random.value < 0.5f) side = -side;
			for (int i = 0; i < 2; i++, side = -side)
			{
				if (!exposed && TryLeanInPlace(point, side)) return;
				if (!TrySample(point, point + side, 0.3f, out NavMeshHit step) ||
				    NavMesh.Raycast(point, step.position, out _, NavMesh.AllAreas)) continue;

				Vector3 back = exposed ? step.position : point;
				Vector3 peek = exposed ? point : step.position;
				if (exposed ? !Hidden(back, observer) : !CanShoot(peek, Vector3.zero, observer)) continue;

				if (!CanStand(step.position) || !CanTraverse(back, peek)) continue;
				if (exposed && TryLeanInPlace(back, peek - back)) return;
				Consider(FindEdge(back, peek, observer));
				return;
			}

			if (!exposed && sheltered && (sample > 0 || guardBase.HasValue))
				Consider(new Position { stop = point, peek = point, hasCover = true, retreatOnly = true });
			else if (exposed && !sheltered && sample > 0)
				Consider(new Position { stop = point, peek = point });
		}

		private bool TryLeanInPlace(Vector3 feet, Vector3 side)
		{
			Vector3 across = Vector3.ProjectOnPlane(side, Vector3.up).normalized;
			if (!TryLean(feet, across, observer, out Vector3 lean)) return false;
			if (Hidden(feet, observer))
			{
				Consider(new Position { stop = feet, peek = feet, lean = lean, hasCover = true });
				return true;
			}

			// Keep the firing angle but tuck the resting stance farther around the corner.
			Vector3 deeper = feet - across * 0.38f;
			if (!TrySample(feet, deeper, 0.12f, out NavMeshHit hit) ||
			    NavMesh.Raycast(feet, hit.position, out _, NavMesh.AllAreas) ||
			    !CanStand(hit.position) || !Hidden(hit.position, observer) ||
			    !CanTraverse(feet, hit.position)) return false;
			Consider(FindEdge(hit.position, feet, observer));
			return true;
		}

		private bool TryLean(Vector3 feet, Vector3 side, Vector3 head, out Vector3 lean)
		{
			lean = side * (LeanDistance * 0.7f);
			if (CanPeek(feet, lean, head)) return true;
			lean = side * LeanDistance;
			return CanPeek(feet, lean, head);
		}

		private Position FindEdge(Vector3 back, Vector3 open, Vector3 observer)
		{
			Position bestPeek = new() { stop = back, peek = open, hasCover = true };
			Vector3 side = Vector3.ProjectOnPlane(open - back, Vector3.up).normalized;
			if (TryLean(back, side, observer, out Vector3 lean))
				return new Position { stop = back, peek = back, lean = lean, hasCover = true };
			Vector3 blocked = back;
			// Bisect the traversable step to find the least exposed firing stance.
			for (int i = 0; i < 4; i++)
			{
				Vector3 probe = (blocked + bestPeek.peek) * 0.5f;
				if (!TrySample(back, probe, 0.12f, out NavMeshHit hit) ||
				    NavMesh.Raycast(back, hit.position, out _, NavMesh.AllAreas) ||
				    !CanStand(hit.position) || !TryLean(hit.position, side, observer, out lean))
				{
					blocked = probe;
					continue;
				}
				bestPeek.peek = hit.position;
				bestPeek.lean = lean;
			}
			if (bestPeek.lean == Vector3.zero && !CanShoot(open, Vector3.zero, observer))
				return new Position { stop = back, peek = back, hasCover = true, retreatOnly = true };
			return bestPeek;
		}

		private float FitPeek(Position candidate, Vector3 head)
		{
			if (CanPeek(candidate.peek, candidate.lean, head, Duck)) return Duck;
			float open = 0, blocked = Duck;
			for (int i = 0; i < 4; i++)
			{
				float depth = (open + blocked) * 0.5f;
				if (CanPeek(candidate.peek, candidate.lean, head, depth)) open = depth;
				else blocked = depth;
			}
			return open;
		}

		private void Consider(Position candidate)
		{
			if (UnsafeStop(candidate.stop) || UnsafeStop(candidate.peek)) return;
			if (guardBase is Vector3 spawn)
			{
				if (Range(candidate.stop, spawn) < 3 || Range(candidate.peek, spawn) < 3) return;
				// In open space spread out once, then wait for usable cover to appear.
				if (!candidate.hasCover && Range(origin, spawn) >= 3 && squad.Spacing(self, origin) >= 2.5f) return;
			}
			Vector3 up = (Vector3.up * EyeHeight + candidate.lean).normalized;
			if (candidate.hasCover && !candidate.retreatOnly) candidate.peekDepth = FitPeek(candidate, observer);
			bool bodyVisible = BodyVisible(candidate.peek, up, candidate.peekDepth, observer);
			if (candidate.hasCover && !candidate.retreatOnly &&
			    (bodyVisible || (otherThreat.HasValue && BodyVisible(candidate.peek, up, candidate.peekDepth, otherThreat.Value))))
			{
				// Keep a safe retreat even when the only shot would expose the torso.
				if (AtStop(candidate) && !urgent) return;
				candidate = new Position
				{
					stop = candidate.stop, peek = candidate.stop, hasCover = true, retreatOnly = true
				};
			}
			if ((needsShot && candidate.retreatOnly) || !squad.Available(self, candidate)) return;
			float range = Mathf.Min(Range(candidate.stop, observer), Range(candidate.peek, observer));
			if (!guardBase.HasValue && range + 0.1f < Mathf.Min(candidate.hasCover ? 3 : 4.5f, Range(origin, observer))) return;
			if (otherThreat.HasValue) range = Mathf.Min(range, Range(candidate.peek, otherThreat.Value));
			float score = Random.Range(0f, 2f);
			score -= RouteRisk(origin, candidate.peek) * 10;
			score -= squad.Memory.Familiarity(candidate.stop) * (urgent ? 2 : 6);
			float spacing = squad.Spacing(self, candidate.stop);
			score += guardBase.HasValue ? Mathf.Min(7, spacing) * 4 : Mathf.Min(4, spacing) * 1.5f;
			float lateral = Mathf.Clamp(Vector3.Dot(candidate.peek - origin, flank), -3, 3);
			score += lateral;
			if (!bodyVisible && !candidate.retreatOnly) score += 9;
			if (candidate.hasCover)
			{
				candidate.concealed = Hidden(candidate.stop, observer);
				score += candidate.concealed ? 40 : 12;
				if (candidate.retreatOnly) score -= 11;
				score += candidate.peekDepth * 4;
				if (candidate.lean != Vector3.zero) score += 7;
				score -= Vector3.Distance(candidate.peek, candidate.stop) * 2;
				Vector3 shoulder = candidate.peek + up * ShoulderHeight(candidate.peekDepth) * scale;
				Vector3 side = Vector3.Cross(Vector3.up, observer - shoulder).normalized * (ShoulderHalfWidth * scale);
				if (!Clear(observer, shoulder + side)) score += 1;
				if (!Clear(observer, shoulder - side)) score += 1;
			}
			if (otherThreat.HasValue && !Hidden(candidate.stop, otherThreat.Value)) score -= 14;
			if (guardBase.HasValue)
			{
				Vector3 eye = candidate.stop + Vector3.up * (EyeHeight * scale);
				if (candidate.hasCover && Sheltered(candidate.stop, Vector3.MoveTowards(eye, observer, 2.5f))) score += 12;
			}
			else score -= RangeCost(range) + DirectApproachCost(origin, candidate.stop, observer);
			candidate.score = score - Vector3.Distance(candidate.stop, origin) * 0.2f;

			int index = count;
			while (index > 0 && shortlist[index - 1].score < candidate.score)
			{
				if (index < shortlist.Length) shortlist[index] = shortlist[index - 1];
				index--;
			}
			if (index == shortlist.Length) return;
			shortlist[index] = candidate;
			count = Mathf.Min(count + 1, shortlist.Length);
		}

		private bool AtStop(Position candidate) => Vector3.Distance(origin, candidate.stop) <= 0.09f;

		public bool CanStep(Vector3 feet, Vector3 next, float radius) =>
			squad.ClearOfPlayers(self, feet, Vector3.MoveTowards(feet, next, 2), radius, true) &&
			CanTraverse(feet, Vector3.MoveTowards(feet, next, 0.55f));

		public bool SetObjectiveRoute(NavMeshAgent agent, NavMeshPath route)
		{
			if (route.status != NavMeshPathStatus.PathComplete) return false;
			// An objective can be across the entire map, beyond the local cover search.
			objectiveCorners ??= corners;
			int length = route.GetCornersNonAlloc(objectiveCorners);
			while (length == objectiveCorners.Length)
			{
				objectiveCorners = new Vector3[length * 2];
				length = route.GetCornersNonAlloc(objectiveCorners);
			}
			return length >= 2 && CanStep(objectiveCorners[0], objectiveCorners[1], 1.35f) &&
			       RouteClear(objectiveCorners, length, 1.35f) && agent.SetPath(route);
		}

		public bool SetRoute(NavMeshAgent agent, NavMeshPath route) =>
			route.status == NavMeshPathStatus.PathComplete &&
			RouteClear(corners, route.GetCornersNonAlloc(corners), 1.35f) && agent.SetPath(route);

		private bool RouteClear(Vector3[] points, int length, float radius)
		{
			if (length < 2 || length >= points.Length) return false;
			// A wall collider can change before its cut reaches the NavMesh.
			for (int i = 1; i < length; i++)
				if (!squad.ClearOfPlayers(self, points[i - 1], points[i], radius) ||
				    CrossesWall(points[i - 1], points[i], StandingHeight * scale)) return false;
			return true;
		}

		private bool TryRoute(NavMeshAgent agent, Vector3 stop, out int length, out float distance, float radius = 1.35f)
		{
			distance = 0;
			length = 0;
			if (!agent.CalculatePath(stop, path) || path.status != NavMeshPathStatus.PathComplete) return false;
			length = path.GetCornersNonAlloc(corners);
			if (!RouteClear(corners, length, radius)) return false;
			for (int i = 1; i < length; i++) distance += Vector3.Distance(corners[i - 1], corners[i]);
			return true;
		}

		private float ExposureSeconds(NavMeshAgent agent, int length, float distance, Vector3 head)
		{
			int segments = Mathf.Clamp(Mathf.CeilToInt(distance / 0.7f), 3, 9);
			float span = distance / segments;
			float seconds = 0;
			for (int i = 0; i < segments; i++)
			{
				float along = (i + 0.5f) * span;
				Vector3 point = PointOnRoute(length, along, out _);
				// Approximate speed at the sample, allowing for the run-up and braking into cover.
				float speed = Mathf.Sqrt(2 * agent.acceleration * Mathf.Min(along, distance - along));
				float duration = span / Mathf.Clamp(speed, 0.5f, Bot.CoverSpeed);
				if (Clear(head, point + Vector3.up * (ChestHeight * scale))) seconds += duration;
				else if (Clear(head, point + Vector3.up * (EyeHeight * scale))) seconds += duration * 0.35f;
			}
			return seconds;
		}

		private void ScoreRoute(NavMeshAgent agent, Position candidate, Vector3 forecastHead)
		{
			if (!squad.Available(self, candidate)) return;
			int length = 0;
			float distance = 0;
			if (!AtStop(candidate) && !TryRoute(agent, candidate.stop, out length, out distance)) return;
			if (distance > 8) return;
			if (guardBase is Vector3 spawn)
			{
				Vector3 entrance = spawn + Vector3.up * EyeHeight;
				for (int i = 1; i < length; i++)
					if (!BotSquad.PassesClear(corners[i - 1], corners[i], entrance, 2)) return;
			}

			for (int i = 1; length > 1 && i <= 3; i++)
			{
				Vector3 point = PointOnRoute(length, distance * i / 4, out _);
				if (!TrySample(origin, point, 0.3f, out NavMeshHit hit) || !CanPass(hit.position)) return;
				point = hit.position;
				candidate.score -= squad.Memory.Risk(point, out _) * 2;
				candidate.score -= Mathf.Max(0, 1.8f - squad.Spacing(self, point)) * 1.5f;
			}
			if (length > 1 && !guardBase.HasValue)
			{
				float exposure = ExposureSeconds(agent, length, distance, observer);
				candidate.score -= exposure * 2 + Mathf.Max(0, exposure - 1) * 10;
				candidate.score -= DirectApproachCost(origin, corners[1], observer) * Mathf.Clamp01(exposure);
			}

			if ((forecastHead - observer).sqrMagnitude > 0.16f)
			{
				if (candidate.hasCover && !Hidden(candidate.stop, forecastHead)) candidate.score -= 3;
				if (!CanShoot(candidate.peek, candidate.lean, forecastHead, candidate.peekDepth)) candidate.score -= 2;
			}

			candidate.score -= distance * (urgent ? 1.5f : 0.35f);
			if (best.hasCover && !candidate.hasCover) return;
			if (candidate.hasCover == best.hasCover && candidate.score <= best.score) return;
			best = candidate;
			bestDistance = distance;
			(bestPath, path) = (path, bestPath);
		}
	}
}
