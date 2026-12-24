using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.Netcode.SyncVariables;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>An authority-owned opponent. Peers reproduce its stance, aim and weapon effects.</summary>
	[RequireComponent(typeof(NavMeshAgent), typeof(TeamOwner))]
	public sealed class Bot : NetworkBehaviour, IDamageable
	{
		private enum Action { Search, Plan, Move, Flank, Hide, Peek, Fire, Return, Pinned, Evade }

		[SerializeField] private CapsuleCollider hitbox;
		[SerializeField] private WeaponVisual weaponPrefab;
		[SerializeField] private GameObject bulletPrefab;
		private const float StartingHealth = 150;
		private readonly NetworkVariable<float> health = new(StartingHealth);
		private readonly NetworkVariable<float> crouchDepth = new();
		private readonly NetworkVariable<Vector3> lean = new();
		private readonly NetworkVariable<Vector3> reach = new();
		private readonly NetworkVariable<Vector3> aimPoint = new();
		public PlayerAvatar Target => target;
		public bool IsFlanking => action == Action.Flank;
		public bool IsCrossing => IsFlanking && plan.hasCover;
		public bool RecentlyFired => lastFiredAt == target && Time.time - lastFired < 0.35f;
		public float CoverReadiness
		{
			get
			{
				if (Evading || IsFlanking) return 0;
				if (RecentlyFired) return 1;
				if ((action is Action.Fire or Action.Peek or Action.Hide or Action.Move) &&
				    plan.hasCover && !plan.retreatOnly) return 0.75f;
				return visible ? 0.45f : 0;
			}
		}
		public int PreferredSide { get; private set; }
		public float Caution { get; private set; }
		public float BodyScale { get; private set; }
		public Vector3 Chest => Stance.TransformPoint(0, BotCover.ChestHeight - lowering * 0.7f, 0);
		public BotCover.Position? Reserved => action switch
		{
			Action.Plan or Action.Pinned => null,
			Action.Search => searchGoal,
			_ => plan
		};
		public float Health => health.Value;
		public float MaxHealth => StartingHealth;
		public event System.Action<Bot> Despawned = delegate { };

		public const float CoverSpeed = 4.5f;
		private const float CrouchPenalty = 0.94f;
		private float patrolSpeed, moveSpeed;
		private TeamOwner teamOwner;
		private Vector3 enemyBase;
		private NavMeshAgent agent;
		private BotSquad squad;
		private BotLearning Learning => squad.Memory.Learning;
		private BotLearning.Tactic tactic;
		private Vector3 tacticStart;
		private int attempt;
		private BulletPool bullets;
		private WeaponVisual weapon;
		private BotPose pose;
		private Renderer[] renderers;
		private BotCover cover;
		private BotPrediction prediction;
		private BotCover.Position plan;
		private BotCover.Position? searchGoal;
		private NavMeshPath path;

		private PlayerAvatar target, attacker, lastFiredAt;
		private Vector3 forecastHead, aim, flankHead, searchHead, searchAim;
		private Vector3 previousStep, lastStep;
		private Vector3? otherThreat;
		private float nextSight, nextShot, nextFlank, nextAssist, stayLowUntil;
		private float lastFired = float.NegativeInfinity;
		private float waitForCoverUntil;
		private bool prefiring;
		private Vector3 lastOpening;
		private float openingSeen = float.NegativeInfinity;
		private PlayerAvatar openingTarget;
		private bool hitPending;
		private Vector3 hitPosition;
		private float escapeRemaining, progressUntil;
		private bool Evading => hitPending || action == Action.Evade;
		private bool visible;
		private int scanIndex, shotsLeft;
		private Action action;
		private float deadline, nextCheck;
		private int peeks;
		private float lowering;
		private Vector3 currentLean, currentReach;
		private Transform Stance => hitbox.transform;
		private Vector3 Eye => pose.Eyes;
		private Vector3 Gun => Stance.TransformPoint(0, BotCover.ShoulderHeight(lowering), 0);
		private Vector3 Muzzle => weapon.transform.TransformPoint(0, 0.057f, 0.134f);

		private void Awake()
		{
			teamOwner = GetComponent<TeamOwner>();
			agent = GetComponent<NavMeshAgent>();
			moveSpeed = patrolSpeed = agent.speed;
			agent.updateRotation = false;
			weapon = Instantiate(weaponPrefab, transform);
			GameObject body = Instantiate(Resources.Load<GameObject>("Bot/Male_Adult_01"), Stance);
			pose = body.AddComponent<BotPose>();
			pose.Initialize(weapon, agent.acceleration);
			renderers = GetComponentsInChildren<Renderer>();
		}

		public void Spawn(byte team, Vector3 enemyBase, BotSquad squad)
		{
			this.enemyBase = enemyBase;
			this.squad = squad;
			PreferredSide = squad.Memory.ChooseSide();
			Caution = squad.Memory.ChooseCaution();
			ChooseTactic(BotLearning.Tactic.Approach);
			previousStep = lastStep = transform.position;
			NetworkObject.Spawn();
			teamOwner.teamSync.Value = team;
		}

		private void ChooseTactic(BotLearning.Tactic tactic)
		{
			this.tactic = tactic;
			tacticStart = transform.position;
			attempt = 0;
		}

		// Replanning in place or losing the scan consumes no history.
		private int RecordAttempt()
		{
			if (attempt == 0) attempt = Learning.Begin(tactic, Caution >= 0.5f);
			return attempt;
		}

		private void RecordArrival()
		{
			if (attempt == 0 && (transform.position - tacticStart).sqrMagnitude >= 0.64f)
				Learning.Arrive(RecordAttempt(), transform.position);
		}

		public override void OnNetworkSpawn()
		{
			// The shared spawn ID keeps sizes consistent on late joins and spreads adjacent IDs apart.
			int heightStep = (int)(NetworkObjectId % 7) * 3 % 7;
			float height = 1.54f + heightStep * 0.03f;
			BodyScale = height / BotCover.StandingHeight;
			Stance.localScale = Vector3.one * BodyScale;
			agent.height = height;
			UpdateHitbox();
		}

		private void Start()
		{
			bullets = BulletPool.Instance;
			if (!IsOwner) return;
			cover = new BotCover(this, squad, NavMesh.GetSettingsByID(agent.agentTypeID).agentClimb);
			prediction = new BotPrediction(cover, bulletPrefab.GetComponent<Bullet>().MetersPerSecond);
			path = new();
			agent.enabled = true;
			nextShot = Time.time + 1;
		}

		public override void OnNetworkDespawn()
		{
			squad?.Release(this);
			agent.enabled = false;
			Despawned.Invoke(this);
		}

		private void Update()
		{
			if (!IsSpawned) return;

			bool shown = PlayerHeadsetStatus.LocalViewAligned;
			foreach (Renderer part in renderers) part.forceRenderingOff = !shown;

			bool driving = IsOwner && agent.enabled && agent.isOnNavMesh;
			float speed = driving ? agent.velocity.magnitude : pose.Speed;
			// Start braking before the body sinks into a stance that can't sustain its current speed.
			float depth = Mathf.MoveTowards(lowering, crouchDepth.Value, 2.5f * Time.deltaTime);
			lowering = Mathf.Min(depth, MaxDepthAtPace(speed / CoverSpeed));
			if (driving)
			{
				float crouch = depth / BotCover.Duck;
				agent.speed = moveSpeed * (1 - CrouchPenalty * crouch * crouch);
				Vector3 facing = target ? aim - Gun : agent.velocity;
				if (!target && action == Action.Search && !agent.hasPath) facing = enemyBase - transform.position;
				facing.y = 0;
				if (facing.sqrMagnitude > 0.001f)
				{
					Quaternion desired = Quaternion.LookRotation(facing);
					float freeAim = target ? 18 : 0;
					float turn = Mathf.Max(0, Quaternion.Angle(transform.rotation, desired) - freeAim);
					transform.rotation = Quaternion.RotateTowards(transform.rotation, desired, Mathf.Min(turn, 240 * Time.deltaTime));
				}
			}

			pose.Depth = lowering;
			float leanSpeed = lean.Value == Vector3.zero ? 3.2f : 1.95f;
			currentLean = Vector3.MoveTowards(currentLean, lean.Value, leanSpeed * Time.deltaTime);
			Stance.rotation = Quaternion.FromToRotation(Vector3.up, Vector3.up * BotCover.EyeHeight + currentLean)
			                  * transform.rotation;
			UpdateHitbox();
			currentReach = Vector3.MoveTowards(currentReach, reach.Value, 2.1f * Time.deltaTime);
			pose.AimWeapon(Gun, currentReach, aimPoint.Value, transform.rotation);
		}

		private static float MaxDepthAtPace(float fraction) =>
			BotCover.Duck * Mathf.Sqrt(Mathf.Clamp01((1 - fraction) / CrouchPenalty));

		private void ChooseTravelStance(Vector3 destination, float depth, bool urgent)
		{
			float distance = Vector3.Distance(transform.position, destination);
			float pace = Mathf.Lerp(urgent ? 0.55f : 0.35f, 1, Mathf.InverseLerp(0.4f, 2.8f, distance));
			moveSpeed = urgent ? CoverSpeed : patrolSpeed;
			crouchDepth.Value = distance <= 0.15f ? depth : Mathf.Min(depth, MaxDepthAtPace(pace));
		}

		private void UpdateHitbox()
		{
			float height = BotCover.StandingHeight - lowering;
			if (hitbox.height == height) return;
			hitbox.height = height;
			hitbox.center = Vector3.up * (height * 0.5f);
		}

		public void Think()
		{
			if (!didStart || !IsOwner) return;
			if (!agent.isOnNavMesh || (Time.time >= nextSight && !cover.HasSupport(transform.position)))
			{
				NetworkObject.Despawn();
				return;
			}

			if (Time.time >= nextSight)
			{
				nextSight = Time.time + 0.1f;
				if ((transform.position - lastStep).sqrMagnitude > 1.44f)
				{
					previousStep = lastStep;
					lastStep = transform.position;
				}
				LookForPlayers();
				if (Evading)
				{
					Evade();
					hitPending = false;
					return;
				}
				if (agent.hasPath && !NextStepClear())
				{
					agent.ResetPath();
					if (target) Plan();
					else deadline = 0;
				}
				if (target) RespondToContact();
				if (target && (visible || action is Action.Fire or Action.Peek or Action.Hide)) ReactToExposure();
				AimWeapon();
			}
			if (Evading) return;
			if (Time.time >= nextShot && (visible || prefiring)) TryFire();

			if (IsFlanking)
			{
				ContinueFlank();
				return;
			}

			if (target && !visible && action != Action.Search)
			{
				// A deliberate retreat and crouch can outlast the normal lost-sight delay.
				bool usingCover = action == Action.Plan || plan.hasCover;
				if (prediction.Age >= (usingCover ? BotPrediction.MemorySeconds : 0.65f))
				{
					Search();
					return;
				}
			}

			if (action == Action.Plan)
			{
				if (!cover.Advance(agent, forecastHead, out plan)) return;
				if (float.IsNegativeInfinity(plan.score))
				{
					if (!visible) Search();
					else
					{
						action = Action.Pinned;
						crouchDepth.Value = BotCover.Duck;
						deadline = Time.time + 0.45f;
					}
					return;
				}
				action = Action.Move;
				ChooseTactic(plan.retreatOnly ? BotLearning.Tactic.Withdraw :
					plan.hasCover ? BotLearning.Tactic.Peek : BotLearning.Tactic.Approach);
				ChooseTravelStance(plan.stop, plan.hasCover ? plan.hideDepth : 0, plan.hasCover);
				deadline = Time.time + 4;
				nextCheck = Time.time;
				peeks = plan.retreatOnly ? 0 : plan.hasCover ? ChoosePeeks() : 1;
				return;
			}

			if (action is Action.Search or Action.Pinned)
			{
				if (action == Action.Search && !target && searchGoal is BotCover.Position waypoint &&
				    !StillBraking && (transform.position - waypoint.stop).sqrMagnitude < 0.04f)
				{
					agent.ResetPath();
					searchGoal = null;
					squad.Memory.RememberStop(waypoint.stop);
					RecordArrival();
					if (waypoint.hasCover) crouchDepth.Value = BotCover.Duck;
					deadline = Time.time + (waypoint.hasCover ? 0.2f + Caution * 0.85f : Caution * 0.2f);
				}
				if (Time.time < deadline && (!agent.hasPath ||
				    (!agent.isPathStale && agent.pathStatus == NavMeshPathStatus.PathComplete))) return;
				if (visible)
					Plan();
				else
					Search();
				return;
			}

			if (Time.time >= nextCheck)
			{
				nextCheck = Time.time + 0.4f;
				Vector3 threat = prefiring && action == Action.Fire ? aimPoint.Value : prediction.Head;
				if (plan.hasCover && (!cover.StillUseful(plan, threat) ||
				    (visible && action == Action.Move && cover.ExpectFlank(plan, prediction.Head, forecastHead))))
				{
					Plan();
					return;
				}
			}

			if (action == Action.Hide)
			{
				if (Time.time < deadline || lowering != crouchDepth.Value || currentLean != Vector3.zero) return;
				if (peeks-- > 0)
				{
					Step(Action.Peek, plan.peek);
				}
				else if (!TryRelocate()) Plan();
				return;
			}

			if (action == Action.Fire)
			{
				if (Time.time < deadline) return;
				Retreat();
				return;
			}

			Vector3 destination = action == Action.Peek ? plan.peek : plan.stop;
			float remaining = Vector3.Distance(transform.position, destination);
			if (remaining > 0.09f || StillBraking)
			{
				if (plan.hasCover && remaining < 0.2f)
					crouchDepth.Value = action == Action.Peek ? plan.peekDepth : plan.hideDepth;
				if (Time.time >= deadline || !agent.hasPath || agent.isPathStale ||
				    agent.pathStatus != NavMeshPathStatus.PathComplete) Plan();
				return;
			}

			agent.ResetPath();
			moveSpeed = patrolSpeed;
			if (action == Action.Move) RecordArrival();
			if (plan.hasCover && action != Action.Peek)
			{
				if (action == Action.Move) squad.Memory.RememberStop(plan.stop);
				action = Action.Hide;
				crouchDepth.Value = plan.hideDepth;
				float wait = Random.Range(0.45f, 0.85f) + Caution * 0.95f;
				wait *= 1 - squad.HoldBias(target) * 0.45f;
				deadline = Time.time + (!plan.concealed || squad.InEngagement(this) ? 0.25f : wait);
			}
			else
			{
				action = Action.Fire;
				crouchDepth.Value = plan.peekDepth;
				lean.Value = plan.lean;
				shotsLeft = Random.Range(5, 9);
				deadline = Time.time + Random.Range(1.05f, 1.35f);
			}
		}

		private bool StillBraking => agent.hasPath && agent.velocity.sqrMagnitude > 0.25f;

		private bool ExposedTo(Vector3 head) =>
			cover.BodyVisible(transform.position, Stance.up, lowering, head);

		private bool HiddenFrom(Vector3 head) =>
			cover.FullyHidden(transform.position, head, pose, lowering);

		private void ReactToExposure()
		{
			if (action is Action.Return or Action.Pinned or Action.Flank) return;
			if (action == Action.Plan && crouchDepth.Value == BotCover.Duck) return;
			if (action == Action.Hide)
			{
				if (lowering != crouchDepth.Value || currentLean != Vector3.zero) return;
				if (HiddenFrom(prediction.Head) && (!otherThreat.HasValue || HiddenFrom(otherThreat.Value))) return;
				if (lowering < BotCover.Duck)
				{
					plan.hideDepth = crouchDepth.Value = BotCover.Duck;
					return;
				}
				if (plan.concealed || ExposedTo(prediction.Head) || otherThreat.HasValue)
				{
					cover.RejectHide(plan.stop);
					Plan();
				}
				else deadline = Time.time;
				return;
			}
			if (!ExposedTo(prediction.Head) && (!otherThreat.HasValue || !ExposedTo(otherThreat.Value))) return;

			if (action is Action.Peek or Action.Fire)
			{
				peeks = 0;
				Retreat();
			}
			else if (action is Action.Plan or Action.Search || (action == Action.Move && !plan.hasCover &&
			         cover.Sheltered(transform.position, prediction.Head))) Plan();
		}

		private void Evade()
		{
			Vector3 feet = transform.position;
			if (hitPending) cover.RejectHitSpot(hitPosition);
			Vector3? threat = squad.LastThreat(attacker);
			Vector3? second = target && target != attacker && threat.HasValue ? prediction.Head : otherThreat;
			if (!threat.HasValue && target) threat = prediction.Head;
			if (action != Action.Evade)
			{
				bool keepRoute = (action is Action.Move or Action.Return or Action.Flank) &&
				                 plan.hasCover && !cover.UnsafeStop(plan.stop) && agent.hasPath &&
				                 (!threat.HasValue || cover.Sheltered(plan.stop, threat.Value));
				if (IsCrossing) squad.EndCrossing(this, false);
				action = Action.Evade;
				prefiring = false;
				searchGoal = null;
				agent.isStopped = false;
				if (keepRoute)
				{
					plan.peek = plan.stop;
					plan.retreatOnly = true;
					StartEscape();
				}
				else
				{
					plan = default;
					deadline = 0;
				}
			}

			Vector3 blocked = Vector3.zero;
			bool arrived = plan.retreatOnly && (feet - plan.stop).sqrMagnitude < 0.0225f;
			if (plan.retreatOnly && !arrived)
			{
				float remaining = agent.remainingDistance;
				if (remaining > 0 && remaining < escapeRemaining - 0.08f)
				{
					escapeRemaining = remaining;
					progressUntil = Time.time + 0.55f;
				}
				if (Time.time < progressUntil && agent.hasPath && !agent.isPathStale &&
				    agent.pathStatus == NavMeshPathStatus.PathComplete && NextStepClear())
				{
					if (remaining > 0 && remaining < 0.2f && plan.hasCover) crouchDepth.Value = BotCover.Duck;
					return;
				}
				blocked = ((agent.hasPath ? agent.steeringTarget : plan.stop) - feet).normalized;
				cover.RejectHide(plan.stop);
			}
			if (agent.hasPath) agent.ResetPath();
			crouchDepth.Value = BotCover.Duck;
			bool settled = arrived && !hitPending && !cover.UnsafeStop(feet);
			if (settled && plan.hasCover && lowering < BotCover.Duck && Time.time < stayLowUntil) return;
			bool safe = settled &&
			            (!threat.HasValue || HiddenFrom(threat.Value)) &&
			            (!second.HasValue || HiddenFrom(second.Value));
			if (Time.time >= stayLowUntil)
			{
				if (safe && plan.hasCover) RecordArrival();
				if (target) Plan();
				else Search();
				return;
			}
			if (safe || (!plan.retreatOnly && Time.time < deadline)) return;
			if (cover.TryEscape(agent, threat, second, blocked, out plan)) StartEscape();
			else deadline = Time.time + 0.2f;
		}

		private void StartEscape()
		{
			ChooseTactic(BotLearning.Tactic.Withdraw);
			ChooseTravelStance(plan.stop, BotCover.Duck, true);
			escapeRemaining = float.PositiveInfinity;
			progressUntil = Time.time + 0.55f;
		}

		private void Retreat()
		{
			squad.Release(this);
			lean.Value = Vector3.zero;
			if (!visible) reach.Value = Vector3.zero;
			if (!plan.hasCover)
			{
				Plan();
				return;
			}
			Step(Action.Return, plan.stop);
		}

		private void ResetStance()
		{
			squad.Release(this);
			agent.isStopped = false;
			moveSpeed = patrolSpeed;
			crouchDepth.Value = 0;
			lean.Value = Vector3.zero;
			reach.Value = Vector3.zero;
		}

		private void Plan()
		{
			squad.Release(this);
			agent.isStopped = false;
			agent.ResetPath();
			lean.Value = Vector3.zero;
			if (!visible) reach.Value = Vector3.zero;
			bool exposed = ExposedTo(prediction.Head) || (otherThreat.HasValue && ExposedTo(otherThreat.Value));
			if (exposed) crouchDepth.Value = BotCover.Duck;
			cover.Begin(transform.position, prediction.Head, otherThreat, exposed);
			action = Action.Plan;
		}

		private void Step(Action next, Vector3 point)
		{
			if (Vector3.Distance(transform.position, point) <= 0.09f) agent.ResetPath();
			else if (agent.Raycast(point, out _) || !MoveTo(point))
			{
				Plan();
				return;
			}
			ChooseTravelStance(point, next == Action.Return ? plan.hideDepth : plan.peekDepth, next == Action.Return);
			action = next;
			deadline = Time.time + 1.8f;
		}

		private bool NextStepClear()
		{
			Vector3 feet = transform.position;
			Vector3 next = agent.steeringTarget;
			return squad.ClearOfPlayers(feet, Vector3.MoveTowards(feet, next, 2), IsFlanking ? 1.8f : 1.35f, true) &&
			       cover.CanTraverse(feet, Vector3.MoveTowards(feet, next, 0.55f));
		}

		private bool MoveTo(Vector3 point) =>
			agent.CalculatePath(point, path) && cover.SetRoute(agent, path);

		private void Search()
		{
			ResetStance();
			action = Action.Search;
			searchGoal = null;
			deadline = Time.time + 0.8f;
			if (target && !visible)
			{
				searchHead = prediction.Head;
				if (!prediction.TrySearchPoint(Eye, squad.Flank(this, prediction.Head), squad.ReturnBias(target),
					    squad.ExpectedPush(target), out Vector3 guess, out aim))
					guess = searchHead;
				searchAim = aim;
				if (Approach(guess))
				{
					moveSpeed = CoverSpeed;
					deadline = Time.time + 1.5f;
				}
				else agent.ResetPath();
				return;
			}

			bool approaching = !target && Vector3.Distance(transform.position, enemyBase) > 2;
			moveSpeed = patrolSpeed * Mathf.Lerp(1.2f, 0.72f, Caution);
			if (approaching && cover.TryPatrol(agent, path, enemyBase, out BotCover.Position waypoint, out float distance))
			{
				searchGoal = waypoint;
				ChooseTactic(BotLearning.Tactic.Approach);
				deadline = Time.time + distance / moveSpeed + 1;
				return;
			}
			Vector3 point = approaching ? enemyBase :
				transform.position + Quaternion.Euler(0, Random.Range(-110f, 110f), 0) * transform.forward * 3;
			if (Approach(point, allowDirect: !approaching)) deadline = Time.time + 2;
			else agent.ResetPath();
		}

		private bool Approach(Vector3 goal, bool allowDirect = true)
		{
			Vector3 origin = transform.position;
			Vector3 side = Vector3.Cross(Vector3.up, goal - origin).normalized;
			if (target)
			{
				float distance = BotCover.Range(origin, goal);
				goal = Vector3.Lerp(origin, goal, Mathf.Clamp01(1 - 4.5f / Mathf.Max(0.1f, distance)));
			}
			Vector3 ahead = Vector3.MoveTowards(origin, goal, 4.5f);
			float width = Random.Range(2.1f, 3.1f);
			side *= PreferredSide;
			Vector3 best = default;
			Vector3 direct = default;
			float directScore = float.NegativeInfinity;
			float score = float.NegativeInfinity;
			for (int i = allowDirect ? 0 : 1; i < 4; i++)
			{
				Vector3 point = i switch
				{
					0 => goal,
					1 => ahead + side * width,
					2 => ahead - side * width,
					_ => target ? origin + Vector3.ProjectOnPlane(origin - searchHead, Vector3.up).normalized * 1.8f :
						Vector3.MoveTowards(ahead, origin, 1.8f)
				};
				if (!cover.TrySample(origin, point, 1, out NavMeshHit hit)) continue;
				float spacing = squad.Spacing(this, hit.position);
				if (spacing < 1.8f || cover.UnsafeStop(hit.position) || Vector3.Distance(hit.position, origin) < 0.35f) continue;
				float value = Mathf.Min(4, spacing) - cover.RouteRisk(origin, hit.position) * 3;
				if (target) value -= BotCover.RangeCost(BotCover.Range(hit.position, searchHead));
				if (i == 1) value += 0.65f;
				if (i == 3) value -= 3;
				if (value <= score || !cover.CanStand(hit.position)) continue;
				if (i == 0)
				{
					direct = hit.position;
					directScore = value + 0.75f;
					continue;
				}
				if (NavMesh.Raycast(origin, hit.position, out _, NavMesh.AllAreas)) continue;
				best = hit.position;
				score = value;
			}
			if (directScore > score && MoveTo(direct)) best = direct;
			else if (float.IsNegativeInfinity(score) || !MoveTo(best)) return false;
			searchGoal = new BotCover.Position { stop = best, peek = best };
			ChooseTactic(BotLearning.Tactic.Approach);
			return true;
		}

		private bool CanEngage(PlayerAvatar player) =>
			player.CanInteract && player.IsRoundParticipant && player.Team != teamOwner.Team &&
			(!player.IsInFriendlyBase || MatchReferee.Settings.respawnCondition == RespawnCondition.NextRound);

		private void LookForPlayers()
		{
			PlayerAvatar selected = null;
			Vector3 selectedHead = default;
			float best = float.PositiveInfinity;
			otherThreat = null;
			int index = 0;
			int total = PlayerAvatar.All.Count;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				// Keep checking the target while rotating through the rest of the roster.
				int offset = (index++ + total - scanIndex % total) % total;
				if (offset >= 3 && player != target && !(Evading && player == attacker)) continue;
				if (!CanEngage(player)) continue;
				Vector3 head = player.HeadCenter;
				if (!CanSee(player, Eye, head)) continue;

				squad.Report(this, player, head);
				float distance = Vector3.Distance(Eye, head);
				float score = player == target ? distance * (IsFlanking ? 0.35f : 0.7f) : distance;
				if (Evading && player == attacker) score = 0;
				else if (!Evading && squad.CanAssist(this, player)) score *= 0.4f;
				if (score >= best)
				{
					otherThreat = head;
					continue;
				}
				if (selected) otherThreat = selectedHead;
				best = score;
				selected = player;
				selectedHead = head;
			}
			scanIndex = total == 0 ? 0 : (scanIndex + 3) % total;

			if (hitPending && attacker && attacker != selected && CanEngage(attacker) &&
			    squad.TryLastSighting(attacker, out Vector3 last, out float seen))
			{
				if (selected) otherThreat = selectedHead;
				target = attacker;
				prediction.Remember(last, seen);
				aim = forecastHead = last;
				visible = false;
				return;
			}

			if (selected)
			{
				bool switched = selected != target;
				if (switched || !visible)
				{
					shotsLeft = Random.Range(5, 9);
					nextShot = Mathf.Max(nextShot, Time.time + Random.Range(0.10f, 0.18f));
				}
				prediction.Observe(selectedHead, visible && !switched);
				openingTarget = selected;
				lastOpening = selectedHead;
				openingSeen = Time.time;
				target = selected;
				forecastHead = prediction.ForecastHead();
				squad.Forecast(selected, forecastHead);
				aim = prediction.LeadShot(Muzzle);
				if ((switched || (!visible && action == Action.Search)) && !Evading) Plan();
				visible = true;
			}
			else
			{
				if (!ReferenceEquals(target, null) && (!target || !target.IsSpawned || !target.CanInteract ||
				    !target.IsRoundParticipant || target.Team == teamOwner.Team || prediction.Age >= BotPrediction.MemorySeconds))
				{
					target = null;
					if (Evading)
					{
						visible = false;
						return;
					}
					agent.ResetPath();
					action = Action.Search;
					searchGoal = null;
					deadline = 0;
					ResetStance();
				}
				if (target && visible)
				{
					aim = forecastHead;
					if (action == Action.Search) deadline = Time.time + 0.5f;
				}
				visible = false;

				if (!Evading) TakeReport();
			}
		}

		// Noise can start a search. Only confirmed sightings can direct suppressive fire.
		private void TakeReport()
		{
			if (!squad.TryContact(this, Eye, target ? prediction.LastSeen : float.NegativeInfinity,
				    out BotSquad.Contact contact)) return;
			bool switched = contact.player != target;
			if (!switched && contact.noise && (squad.HoldAngle(this) || squad.IsSuppressing(this))) return;
			target = contact.player;
			prediction.Remember(contact.head, contact.time);
			forecastHead = aim = contact.forecast;
			if (action == Action.Search)
			{
				if (switched || (contact.head - searchHead).sqrMagnitude > 1.44f) deadline = 0;
			}
			else if (contact.gunfire && !IsFlanking && !squad.IsSuppressing(this) && !squad.HoldAngle(this)) Search();
			else if (switched) Plan();
		}

		private int ChoosePeeks()
		{
			float stay = squad.HoldBias(target) - Learning.FlankAdvantage();
			return Mathf.Clamp(Mathf.RoundToInt(Random.Range(0.5f, 3.5f) + stay), 1, 3);
		}

		private bool TryRelocate()
		{
			if (!target || Time.time < nextFlank || squad.HasPartner(this) || squad.HoldAngle(this) || squad.DrawingFire(this, target) ||
			    otherThreat.HasValue || !squad.TryLastSighting(target, out Vector3 head, out _)) return false;

			float risk = squad.Memory.Risk(plan.peek, out _);
			float chance = 0.75f - Caution * 0.5f + risk * 0.5f;
			chance += Learning.FlankAdvantage() * 0.35f - squad.HoldBias(target) * 0.25f;
			if (Random.value > Mathf.Clamp(chance, 0.1f, 0.95f)) return false;
			Vector3 front = Vector3.ProjectOnPlane(transform.position - head, Vector3.up).normalized;
			nextFlank = Time.time + 1;
			if (!cover.TryFlank(agent, head, front, squad.Flank(this, head), false, out BotCover.Position destination,
				    requireCover: true)) return false;
			StartFlank(destination, head);
			return true;
		}

		private void RespondToContact()
		{
			if (IsFlanking) return;
			if (squad.HoldAngle(this))
			{
				if (action == Action.Hide && !plan.retreatOnly)
				{
					peeks = Mathf.Max(1, peeks);
					deadline = Time.time;
				}
				if (action == Action.Search) Plan();
				return;
			}
			if (squad.IsSuppressing(this)) return;
			bool engaged = squad.InEngagement(this);
			if (engaged && action == Action.Hide && peeks > 0)
				deadline = Mathf.Min(deadline, Time.time + 0.2f);

			bool assist = squad.CanAssist(this, target);
			if (Time.time < (assist ? nextAssist : nextFlank) ||
			    squad.DrawingFire(this, target) ||
			    (otherThreat.HasValue && ExposedTo(otherThreat.Value))) return;

			bool preparingShot = action is Action.Peek or Action.Return ||
			                     ((action is Action.Move or Action.Hide) && plan.hasCover && peeks > 0) ||
			                     (action == Action.Fire && deadline - Time.time > 0.65f);
			bool advance = engaged && !preparingShot && Time.time - lastFired > 0.55f &&
			               (!visible || action is Action.Fire or Action.Pinned);
			if (!squad.TryFlankOrder(this, out Vector3 head, out Vector3 front, out Vector3 side))
			{
				if (!squad.TryLastSighting(target, out head, out _)) return;
				if (!advance)
				{
					if (engaged || action is not (Action.Search or Action.Plan or Action.Pinned)) return;
					nextFlank = Time.time + 1.5f;
					if (cover.TryCross(agent, head, squad.Flank(this, head), out BotCover.Position crossing))
						StartFlank(crossing, head);
					return;
				}
				front = Vector3.ProjectOnPlane(transform.position - head, Vector3.up).normalized;
				side = squad.Flank(this, head);
				if (side == Vector3.zero) side = Vector3.Cross(front, Vector3.up);
			}

			nextFlank = Time.time + 1;
			if (assist) nextAssist = Time.time + 0.75f;
			if (cover.TryFlank(agent, head, front, side, advance, out BotCover.Position destination))
				StartFlank(destination, head);
		}

		private void StartFlank(BotCover.Position destination, Vector3 head)
		{
			float initialDepth = lowering;
			ResetStance();
			plan = destination;
			action = Action.Flank;
			ChooseTactic(BotLearning.Tactic.Flank);
			flankHead = head;
			moveSpeed = CoverSpeed;
			deadline = Time.time + 4.4f;
			if (IsCrossing)
			{
				squad.BeginCrossing(this, head);
				if (!visible && squad.WaitForCover(this) && HiddenFrom(head))
				{
					agent.isStopped = true;
					crouchDepth.Value = initialDepth;
					waitForCoverUntil = Time.time + 0.45f;
				}
			}
		}

		private void ContinueFlank()
		{
			bool arrived = Vector3.Distance(transform.position, plan.stop) <= (plan.hasCover ? 0.09f : 0.18f) && !StillBraking;
			bool recent = squad.TryLastSighting(target, out Vector3 head, out _);
			bool lostAngle = recent ? (head - flankHead).sqrMagnitude > 6.25f : !plan.hasCover;
			bool threatened = squad.DrawingFire(this, target) || (otherThreat.HasValue && ExposedTo(otherThreat.Value));
			bool finishCrossing = plan.hasCover && !lostAngle;
			if (agent.isStopped && (Time.time >= waitForCoverUntil || visible || threatened || !squad.WaitForCover(this)))
			{
				agent.isStopped = false;
				crouchDepth.Value = 0;
			}
			if (finishCrossing && Vector3.Distance(transform.position, plan.stop) < 0.35f)
				crouchDepth.Value = plan.hideDepth;
			if (!arrived && !lostAngle && (!threatened || finishCrossing) && Time.time < deadline && agent.hasPath &&
			    !agent.isPathStale && agent.pathStatus == NavMeshPathStatus.PathComplete) return;

			if (IsCrossing) squad.EndCrossing(this, arrived && finishCrossing);
			agent.isStopped = false;
			agent.ResetPath();
			moveSpeed = patrolSpeed;
			nextFlank = nextAssist = Time.time + (lostAngle ? 0 : 1.25f);
			if (arrived && finishCrossing)
			{
				action = Action.Move;
				nextFlank = Time.time + 3;
				peeks = ChoosePeeks();
				nextCheck = 0;
				return;
			}
			if (arrived)
			{
				squad.Memory.RememberStop(plan.stop);
				RecordArrival();
			}
			if (arrived && visible && !threatened && !ExposedTo(prediction.Head))
			{
				action = Action.Fire;
				shotsLeft = Random.Range(5, 9);
				deadline = Time.time + 1;
			}
			else if (target && prediction.Age < BotPrediction.MemorySeconds) Plan();
			else Search();
		}

		private void AimWeapon()
		{
			prefiring = false;
			bool protectedShot = action == Action.Fire && plan.hasCover && Time.time < deadline;
			bool pushing = IsFlanking || (agent.hasPath && (action is Action.Search or Action.Move));
			bool canPrefire = !visible && action is not (Action.Hide or Action.Return) &&
			                  (pushing || RecentlyFired || squad.HoldAngle(this) || action is Action.Peek or Action.Fire);
			if (target && CanEngage(target) && (protectedShot || canPrefire) &&
			    squad.TrySighting(this, out Vector3 last, out Vector3 forecast))
			{
				bool anticipate = pushing && squad.ReturnBias(target) < 0.3f;
				if (anticipate && action == Action.Search && searchHead == last && (forecast - last).sqrMagnitude < 0.04f)
					forecast = searchAim;
				Vector3 point = visible ? prediction.Head : cover.SuppressionPoint(Eye, last, forecast, anticipate);
				// A teammate's newer sighting can be behind the wall on this side of the crossing.
				if (!visible && openingTarget == target && Time.time - openingSeen < 2.5f &&
				    (lastOpening - last).sqrMagnitude < 4 && !cover.Clear(Eye, point))
					point = lastOpening;
				if ((!protectedShot || (!ExposedTo(last) && !ExposedTo(point))) && CanSee(target, Eye, point) &&
				    cover.TryReach(Gun, point, lean.Value, out Vector3 hold))
				{
					if (protectedShot) deadline = squad.Suppress(this, deadline);
					if (!visible)
					{
						prefiring = true;
						aim = point;
						shotsLeft = Mathf.Clamp(shotsLeft, 1, 4);
					}
					aimPoint.Value = visible && cover.Clear(Gun + hold, aim) ? aim : point;
					reach.Value = hold;
					return;
				}
			}

			squad.Release(this);
			if (visible && cover.TryReach(Gun, prediction.Head, lean.Value, out Vector3 extension))
			{
				aimPoint.Value = aim == prediction.Head || cover.Clear(Gun + extension, aim) ? aim : prediction.Head;
				reach.Value = extension;
			}
			else reach.Value = Vector3.zero;
		}

		private bool CanSee(PlayerAvatar player, Vector3 from, Vector3 point)
		{
			if (Physics.Linecast(point, from, BotCover.ObstacleMask, QueryTriggerInteraction.Ignore)) return false;
			return !Physics.Linecast(from, point, out RaycastHit hit, Physics.DefaultRaycastLayers,
				QueryTriggerInteraction.Ignore) || hit.collider.transform.IsChildOf(player.HeadTransform);
		}

		private void TryFire()
		{
			if (reach.Value == Vector3.zero || currentReach == Vector3.zero ||
			    !target || !CanEngage(target) || (aim - Gun).sqrMagnitude < 1) return;

			if (!visible && (!prefiring || action is Action.Return or Action.Hide ||
			    !squad.TryLastSighting(target, out _, out _))) return;
			// Unseen shots use the estimated opening even if the player has already moved away.
			Vector3 head = visible ? target.HeadCenter : aimPoint.Value;
			if (!CanSee(target, Eye, head)) return;
			if (action == Action.Fire && ExposedTo(head))
			{
				Retreat();
				if (!visible) return;
			}
			Vector3 muzzle = Muzzle;
			Vector3 pivot = pose.WeaponPivot;
			if (Physics.Linecast(Gun, pivot, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ||
			    Physics.Linecast(pivot, Gun, BotCover.ObstacleMask, QueryTriggerInteraction.Ignore) ||
			    Physics.Linecast(pivot, muzzle, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ||
			    Physics.Linecast(muzzle, pivot, BotCover.ObstacleMask, QueryTriggerInteraction.Ignore) ||
			    !CanSee(target, muzzle, head))
			{
				if (action == Action.Fire && squad.IsSuppressing(this) && !squad.HoldAngle(this)) Retreat();
				return;
			}

			Vector3 shot = visible ? head + (aimPoint.Value - prediction.Head) : head;
			if (shot != head && !CanSee(target, muzzle, shot)) shot = head;
			Vector3 direction = shot - muzzle;
			if (Vector3.Angle(weapon.transform.forward, direction) > 8) return;
			float dispersion = agent.velocity.sqrMagnitude > 0.25f ? 0.08f : 0.05f;
			Vector3 spread = Random.insideUnitSphere * (direction.magnitude * dispersion);
			if ((!visible || squad.IsSuppressing(this) || squad.HoldAngle(this)) &&
			    !CanSee(target, muzzle, shot + spread)) return;
			ushort shotId = bullets.Fire(bulletPrefab, new Ray(muzzle, direction + spread), fromBot: true);
			Learning.Fire(RecordAttempt(), shotId, target, transform.position, visible);
			lastFiredAt = target;
			lastFired = Time.time;
			FireRpc();
			if (--shotsLeft > 0)
			{
				nextShot = Time.time + 0.1f;
				return;
			}

			bool supporting = squad.IsSuppressing(this) || squad.HoldAngle(this);
			shotsLeft = visible ? Random.Range(5, 9) : Random.Range(3, 5);
			nextShot = Time.time + (!visible && !supporting ? Random.Range(0.5f, 0.8f) : Random.Range(0.22f, 0.38f));
			if (action == Action.Fire && plan.hasCover && !supporting && visible) deadline = Time.time;
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void FireRpc()
		{
			if (PlayerHeadsetStatus.LocalViewAligned) weapon.PlayFire();
		}

		public void Damage(IDamageable.Data data)
		{
			if (IsSpawned) DamageRpc(data);
		}

		[Rpc(SendTo.Owner)]
		private void DamageRpc(IDamageable.Data data, RpcParams rpc = default)
		{
			if (!IsSpawned || !IsOwner || !SyncBus.IsAuthority || Health <= 0 || MatchReferee.State != MatchState.Playing)
				return;
			if (rpc.Receive.SenderClientId != data.playerID || !float.IsFinite(data.damage) || data.damage <= 0)
				return;
			if (!PlayerAvatar.All.TryGetValue(data.playerID, out PlayerAvatar shooter) || !shooter.IsRoundParticipant ||
			    shooter.Team == teamOwner.Team)
				return;

			health.Value = Mathf.Max(0, Health - MatchReferee.Settings.ApplyDamageMultiplier(data.damage));
			Learning.TakeDamage(RecordAttempt(), transform.position, Health <= 0);
			if (Health > 0)
			{
				squad.ReportHit(shooter, this);
				squad.Release(this);
				attacker = shooter;
				hitPosition = transform.position;
				hitPending = true;
				nextSight = 0;
				stayLowUntil = Time.time + 1.8f;
				lean.Value = Vector3.zero;
				reach.Value = Vector3.zero;
				if (action != Action.Evade) crouchDepth.Value = BotCover.Duck;
				return;
			}
			Vector3? failedCover = Reserved is BotCover.Position spot && spot.hasCover &&
			                       (spot.stop - transform.position).sqrMagnitude < 3 ? spot.stop : null;
			squad.ReportLoss(shooter, transform.position, previousStep, failedCover);
			NetworkObject.Despawn();
			MatchReferee.Instance.Score(shooter.Team, MatchReferee.Settings.pointsPerKill);
		}
	}
}
