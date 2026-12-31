using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Objects.Gameplay.Base;
using Anaglyph.LaserTag.Objects.Gameplay.Flag;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Serialization;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>An authority-owned opponent. Peers reproduce its stance, aim and weapon effects.</summary>
	[RequireComponent(typeof(NavMeshAgent), typeof(TeamOwner))]
	public sealed class Bot : NetworkBehaviour, IDamageable, IProjectileDamageReceiver
	{
		private enum Action { Search, FindGuard, Guard, Plan, Move, Flank, Hide, Peek, Fire, Return, Pinned, Evade, RunFlag }

		[FormerlySerializedAs("hitbox")]
		[SerializeField] private Transform stance;
		[SerializeField] private Transform helmet;
		[SerializeField] private BotPose pose;
		[SerializeField] private BotDebris debrisPrefab;
		[SerializeField] private WeaponVisual weaponPrefab;
		[SerializeField] private GameObject bulletPrefab;
		private const float StartingHealth = 150;
		private readonly NetworkVariable<float> health = new(StartingHealth);
		private readonly NetworkVariable<float> crouchDepth = new();
		private readonly NetworkVariable<Vector3> lean = new();
		private readonly NetworkVariable<Vector3> reach = new();
		private readonly NetworkVariable<Vector3> leftReach = new();
		private readonly NetworkVariable<Vector3> aimPoint = new();
		public PlayerAvatar Target => target;
		public byte Team => teamOwner.Team;
		public Vector3 Eye => pose.Eyes;
		public bool IsInFriendlyBase => InFriendlyBase(Eye);
		public bool IsFlanking => action == Action.Flank;
		public bool IsCrossing => IsFlanking && plan.hasCover;
		public bool RecentlyFired => lastFiredAt == target && Time.time - lastFired < 0.35f;
		public float CoverReadiness
		{
			get
			{
				if (Evading || IsFlanking || action == Action.RunFlag) return 0;
				if (RecentlyFired) return 1;
				if ((action is Action.Fire or Action.Peek or Action.Hide or Action.Move) &&
				    plan.hasCover && !plan.retreatOnly) return 0.75f;
				return visible || prefiring ? 0.55f : 0;
			}
		}
		public int PreferredSide { get; private set; }
		public float Caution { get; private set; }
		public float BodyScale { get; private set; }
		public Vector3 Chest => stance.TransformPoint(0, BotCover.ChestHeight - lowering * 0.7f, 0);
		public BotCover.Position? Reserved => action switch
		{
			Action.Plan or Action.Pinned or Action.FindGuard or Action.RunFlag => null,
			Action.Search => searchGoal,
			_ => plan
		};
		public float Health => health.Value;
		public float MaxHealth => StartingHealth;
		public static event System.Action<Bot> Spawned = delegate { };
		public event System.Action<Bot> Despawned = delegate { };

		public const float CoverSpeed = 4.5f;
		private const float CloseRange = 2f;
		private const float CrouchPenalty = 0.94f;
		private float patrolSpeed, moveSpeed;
		private TeamOwner teamOwner;
		private Vector3 enemyBase;
		private NavMeshAgent agent;
		private BotSquad squad;
		private Flag objective;
		private bool returningFlag;
		private float nextFlagProbe;
		private int flagProbe;
		private BotLearning Learning => squad.Memory.Learning;
		private BotLearning.Tactic tactic;
		private Vector3 tacticStart;
		private int attempt;
		private BulletPool bullets;
		private BotBlaster primary, leftBlaster, lastBlaster;
		private Renderer[] renderers;
		private bool? renderersShown;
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
		private bool waitingToRetryShot;
		private bool hitPending;
		private Vector3 hitPosition;
		private float previousRemaining, progressUntil;
		private bool Evading => hitPending || action == Action.Evade;
		private bool CommittedToRoute => Evading || action == Action.RunFlag;
		private bool visible, close;
		private int scanIndex, shotsLeft;
		private Action action;
		private float deadline, nextCheck;
		private float resumePatrol;
		private Vector3 guardApproach;
		private bool watching;
		private int peeks;
		private float lowering;
		private Vector3 currentLean;
		private readonly RaycastHit[] sightHits = new RaycastHit[24];
		private Vector3 Gun => stance.TransformPoint(0, BotCover.ShoulderHeight(lowering), 0);

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void Init() => Spawned = delegate { };

		private void Awake()
		{
			teamOwner = GetComponent<TeamOwner>();
			agent = GetComponent<NavMeshAgent>();
			moveSpeed = patrolSpeed = agent.speed;
			agent.updateRotation = false;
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
			// Every peer derives the same height and loadout, including late joiners.
			int heightStep = (int)(NetworkObjectId % 7) * 3 % 7;
			float height = 1.54f + heightStep * 0.03f;
			BodyScale = height / BotCover.StandingHeight;
			stance.localScale = Vector3.one * BodyScale;
			agent.height = height;

			lastBlaster = null;
			primary ??= new BotBlaster(Instantiate(weaponPrefab, transform));
			if (NetworkObjectId % 3 == 0)
				leftBlaster ??= new BotBlaster(Instantiate(weaponPrefab, transform));
			else if (leftBlaster != null)
			{
				leftBlaster.Visual.gameObject.SetActive(false);
				Destroy(leftBlaster.Visual.gameObject);
				leftBlaster = null;
			}
			pose.Initialize(primary, leftBlaster, agent.acceleration);
			pose.enabled = true;
			renderers = GetComponentsInChildren<Renderer>();
			renderersShown = null;
			Spawned.Invoke(this);
		}

		private void Start()
		{
			bullets = BulletPool.Instance;
			if (!IsOwner) return;
			cover = new BotCover(this, squad, agent);
			prediction = new BotPrediction(cover, bulletPrefab.GetComponent<Bullet>().MetersPerSecond);
			path = new();
			agent.enabled = true;
			nextShot = Time.time + 1;
		}

		public override void OnNetworkDespawn()
		{
			squad?.ForgetObserver(this);
			pose.enabled = false;
			agent.enabled = false;
			Despawned.Invoke(this);
		}

		private void Update()
		{
			if (!IsSpawned) return;

			using AndroidTrace trace = new("Bot.Update");
			bool shown = PlayerHeadsetStatus.LocalViewAligned;
			if (renderersShown != shown)
			{
				renderersShown = shown;
				foreach (Renderer part in renderers) part.forceRenderingOff = !shown;
			}

			bool driving = IsOwner && agent.enabled && agent.isOnNavMesh;
			Vector3 velocity = driving ? agent.velocity : default;
			float speed = driving ? velocity.magnitude : pose.Speed;
			// Start braking before the body sinks into a stance that can't sustain its current speed.
			float depth = Mathf.MoveTowards(lowering, crouchDepth.Value, 2.5f * Time.deltaTime);
			lowering = Mathf.Min(depth, MaxDepthAtPace(speed / CoverSpeed));
			if (driving)
			{
				float crouch = depth / BotCover.Duck;
				agent.speed = moveSpeed * (1 - CrouchPenalty * crouch * crouch);
				Vector3 facing = target ? aim - Gun : velocity;
				if (!target && !agent.hasPath)
				{
					if (action == Action.Search) facing = enemyBase - transform.position;
					if (action is Action.FindGuard or Action.Guard) facing = guardApproach - transform.position;
				}
				facing.y = 0;
				if (facing.sqrMagnitude > 0.001f)
				{
					Quaternion desired = Quaternion.LookRotation(facing);
					float freeAim = target ? 18 : 0;
					Quaternion current = transform.rotation;
					float turn = Quaternion.Angle(current, desired) - freeAim;
					const float turnSpeed = 240;
					if (turn > 0) transform.rotation = Quaternion.RotateTowards(current, desired, Mathf.Min(turn, turnSpeed * Time.deltaTime));
				}
			}

			pose.Depth = lowering;
			float leanSpeed = lean.Value == Vector3.zero ? 3.2f : 1.95f;
			currentLean = Vector3.MoveTowards(currentLean, lean.Value, leanSpeed * Time.deltaTime);
			stance.rotation = Quaternion.FromToRotation(Vector3.up, Vector3.up * BotCover.EyeHeight + currentLean)
			                  * transform.rotation;
			Vector3 forward = transform.forward;
			Vector3 look = aimPoint.Value - Eye;
			if (aimPoint.Value == Vector3.zero && reach.Value == Vector3.zero && leftReach.Value == Vector3.zero)
			{
				float phase = SharedNetworkTime.TimeAsFloat * 1.6f + NetworkObjectId % 17;
				look = Quaternion.AngleAxis(32 * Mathf.Sin(phase), Vector3.up) * forward;
			}
			pose.TurnHead(forward, look);
			Vector3 gun = Gun;
			Quaternion rotation = transform.rotation;
			primary.Aim(gun, reach.Value, aimPoint.Value, rotation, leftBlaster == null ? 0 : 1);
			leftBlaster?.Aim(gun, leftReach.Value, aimPoint.Value, rotation, -1);

			if (driving && !waitingToRetryShot && (visible || prefiring) && Time.time >= nextShot &&
			    (!squad.WaitingForRespawn || Evading) && MatchReferee.State == MatchState.Playing && SyncBus.IsAuthority)
				TryFire();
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

		public void Think()
		{
			if (!didStart || !IsOwner) return;
			using AndroidTrace trace = new("Bot.Think");
			if (!agent.isOnNavMesh || (Time.time >= nextSight && !cover.HasSupport(transform.position)))
			{
				NetworkObject.Despawn();
				return;
			}

			if (!Evading && MatchReferee.Settings.pointsPerFlagCapture > 0) PursueFlag();
			if (squad.WaitingForRespawn && !CommittedToRoute)
			{
				if (watching || action is not (Action.FindGuard or Action.Guard)) BeginGuard();
				if (Time.time >= nextSight)
				{
					nextSight = Time.time + 0.1f;
					if (agent.hasPath && !NextStepClear()) BeginGuard();
				}
				resumePatrol = Time.time + 3 + Caution * 4;
				Guard();
				return;
			}

			if (Time.time >= nextSight)
			{
				if ((transform.position - lastStep).sqrMagnitude > 1.44f)
				{
					previousStep = lastStep;
					lastStep = transform.position;
				}
				LookForPlayers();
				nextSight = Time.time + (close ? 0.05f : 0.1f);
				if (Evading)
				{
					Evade();
					hitPending = false;
					if (!visible)
					{
						LowerWeapons();
						return;
					}
				}
				else if (action != Action.RunFlag) ReactToPlayers();
				AimWeapon();
			}
			waitingToRetryShot = false;
			if (CommittedToRoute) return;

			if (action is Action.FindGuard or Action.Guard)
			{
				if (Time.time < resumePatrol) Guard();
				else Search();
				return;
			}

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
					if (IsInFriendlyBase) deadline = 0;
					else
					{
						if (waypoint.hasCover) crouchDepth.Value = BotCover.Duck;
						deadline = Time.time + (waypoint.hasCover ? 0.2f + Caution * 0.85f : Caution * 0.2f);
					}
				}
				if (Time.time < deadline)
				{
					if (action == Action.Pinned || (target && !agent.hasPath) || searchGoal is not BotCover.Position goal ||
					    MakingProgress(agent.remainingDistance, 0.75f)) return;
					if (!target) cover.RejectHide(goal.stop);
				}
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
				{
					crouchDepth.Value = action == Action.Peek ? plan.peekDepth : plan.hideDepth;
					if (action == Action.Peek) lean.Value = plan.lean;
				}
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
				if (squad.LastAlive) wait = Random.Range(0.12f, 0.28f);
				else if (!plan.concealed || squad.InEngagement(this)) wait = 0.25f;
				deadline = Time.time + wait;
			}
			else
			{
				action = Action.Fire;
				crouchDepth.Value = plan.peekDepth;
				lean.Value = plan.lean;
				shotsLeft = Random.Range(5, 9);
				deadline = Time.time + (squad.LastAlive && plan.hasCover ? 1.8f : Random.Range(1.05f, 1.35f));
			}
		}

		private bool StillBraking => agent.hasPath && agent.velocity.sqrMagnitude > 0.25f;

		private bool ExposedTo(Vector3 head) =>
			cover.BodyVisible(transform.position, stance.up, lowering, head);

		private bool HiddenFrom(Vector3 head) =>
			cover.FullyHidden(transform.position, head, pose, lowering);

		private void ReactToPlayers()
		{
			if (agent.hasPath && !NextStepClear())
			{
				agent.ResetPath();
				if (target) Plan();
				else
				{
					if (searchGoal.HasValue) cover.RejectHide(searchGoal.Value.stop);
					deadline = 0;
				}
			}
			if (!target) return;
			RespondToContact();
			if (visible || action is Action.Fire or Action.Peek or Action.Hide) ReactToExposure();
		}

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
				cover.RejectHide(plan.stop);
				Plan();
				return;
			}
			// A blocked peek can leave an arm visible long after the head stops moving.
			if (action == Action.Fire && plan.hasCover && !visible && !prefiring &&
			    currentLean == plan.lean && lowering == plan.peekDepth && !HiddenFrom(prediction.Head))
			{
				peeks = 0;
				Retreat();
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
			Vector3? threat = squad.LastThreat(this, attacker);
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
				if (MakingProgress(remaining, 0.55f) && NextStepClear())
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
				else if (squad.WaitingForRespawn) BeginGuard();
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
			previousRemaining = float.PositiveInfinity;
			progressUntil = Time.time + 0.55f;
		}

		private void Retreat()
		{
			lean.Value = Vector3.zero;
			if (!visible) LowerWeapons();
			if (!plan.hasCover)
			{
				Plan();
				return;
			}
			Step(Action.Return, plan.stop);
		}

		private void ResetStance()
		{
			agent.isStopped = false;
			moveSpeed = patrolSpeed;
			crouchDepth.Value = 0;
			lean.Value = Vector3.zero;
			if (!visible) LowerWeapons();
		}

		private void Plan()
		{
			agent.isStopped = false;
			agent.ResetPath();
			lean.Value = Vector3.zero;
			if (!visible) LowerWeapons();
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

		private bool NextStepClear() =>
			cover.CanStep(transform.position, agent.steeringTarget, IsFlanking ? 1.8f : 1.35f);

		private bool MoveTo(Vector3 point) =>
			agent.CalculatePath(point, path) && cover.SetRoute(agent, path);

		private bool MoveToObjective(Vector3 point) =>
			agent.CalculatePath(point, path) && cover.SetObjectiveRoute(agent, path);

		private bool InFriendlyBase(Vector3 eye)
		{
			foreach (Base home in Base.AllBases)
				if (home && home.isActiveAndEnabled && home.Team == Team && home.Contains(eye)) return true;
			return false;
		}

		public bool CanReachFlag(Flag flag) => CanReachFlag(flag, Chest, Eye);

		private bool CanReachFlag(Flag flag, Vector3 chest, Vector3 eye)
		{
			if (!flag.Contains(chest) || InFriendlyBase(eye)) return false;
			Vector3 pole = flag.transform.position;
			pole.y = chest.y;
			return cover.Clear(chest, pole);
		}

		public bool IsRunnerFor(Flag flag) => IsSpawned && IsOwner && objective == flag && squad.FlagRunner == this;

		private void PursueFlag()
		{
			if (squad.FlagRunner && squad.FlagRunner != this) return;

			bool carrying = objective && objective.BotHolder == this;
			bool approaching = objective && !returningFlag && objective.AvailableTo(Team);
			if ((carrying && IsInFriendlyBase) || (approaching && objective.TryTake(this)))
			{
				if (agent.hasPath) agent.ResetPath();
				return;
			}

			if (action == Action.RunFlag)
			{
				if ((approaching || carrying && returningFlag) && MakingProgress(agent.remainingDistance, 1) &&
				    (Time.time < nextSight || NextStepClear())) return;
				agent.ResetPath();
				action = Action.Search;
				deadline = 0;
			}
			if (carrying && !returningFlag)
			{
				flagProbe = 0;
				nextFlagProbe = 0;
			}
			returningFlag = carrying;
			if (!carrying && squad.FlagRunner == this)
			{
				objective = null;
				squad.FlagRunner = null;
			}

			// Try the center, then alternate approaches if the scan or another player blocks it.
			if (Time.time < nextFlagProbe) return;
			nextFlagProbe = Time.time + 0.5f;
			int probe = flagProbe++ % 9;
			Vector3 offset = probe == 0 ? Vector3.zero : Quaternion.Euler(0, 45 * probe, 0) * Vector3.forward;
			if (carrying)
			{
				foreach (Base home in Base.AllBases)
				{
					if (!home || !home.isActiveAndEnabled || home.Team != Team ||
					    !TryObjectiveFloor(home.transform.position + offset * 0.8f, out Vector3 floor) ||
					    !home.Contains(floor + Vector3.up * (BotCover.EyeHeight * BodyScale)) || !MoveToObjective(floor)) continue;
					BeginFlagRun(objective);
					return;
				}
				return;
			}

			foreach (Flag flag in Flag.AllFlags)
			{
				if (!flag.AvailableTo(Team)) continue;
				if (CanReachFlag(flag))
				{
					agent.ResetPath();
					BeginFlagRun(flag);
					return;
				}
				if (!TryObjectiveFloor(flag.transform.position + offset * 0.38f, out Vector3 floor) ||
				    !CanReachFlag(flag, floor + Vector3.up * (BotCover.ChestHeight * BodyScale),
					    floor + Vector3.up * (BotCover.EyeHeight * BodyScale)) || !MoveToObjective(floor)) continue;
				BeginFlagRun(flag);
				return;
			}
		}

		private bool TryObjectiveFloor(Vector3 point, out Vector3 floor)
		{
			if (!BotCover.TryFloorBelow(point + Vector3.up, out floor))
			{
				if (!NavMesh.SamplePosition(point, out NavMeshHit hit, 1.25f, NavMesh.AllAreas)) return false;
				floor = hit.position;
			}
			return cover.CanStand(floor);
		}

		private void BeginFlagRun(Flag flag)
		{
			if (IsCrossing) squad.EndCrossing(this, false);
			ResetStance();
			ChooseTactic(BotLearning.Tactic.Approach);
			plan = default;
			searchGoal = null;
			action = Action.RunFlag;
			objective = flag;
			squad.FlagRunner = this;
			previousRemaining = float.PositiveInfinity;
			progressUntil = Time.time + 1;
		}

		private bool MakingProgress(float remaining, float timeout)
		{
			if (remaining > 0 && remaining < previousRemaining - 0.08f)
			{
				previousRemaining = remaining;
				progressUntil = Time.time + timeout;
			}
			return Time.time < progressUntil && agent.hasPath && !agent.isPathStale &&
			       agent.pathStatus == NavMeshPathStatus.PathComplete;
		}

		private void BeginGuard()
		{
			if (IsCrossing) squad.EndCrossing(this, false);
			target = attacker = null;
			visible = close = prefiring = false;
			ResetStance();
			agent.ResetPath();
			otherThreat = null;
			action = Action.FindGuard;
			guardApproach = cover.BeginGuard(agent, enemyBase);
			watching = false;
		}

		private void Guard()
		{
			if (action == Action.FindGuard)
			{
				if (!cover.Advance(agent, guardApproach, out plan)) return;
				if (float.IsNegativeInfinity(plan.score))
					plan = new BotCover.Position { stop = transform.position, peek = transform.position };
				action = Action.Guard;
				ChooseTravelStance(plan.stop, plan.hideDepth, true);
				deadline = Time.time + 4;
				nextCheck = Time.time + (plan.hasCover ? 0.8f : Random.Range(1.5f, 2.5f));
			}

			if (Time.time >= nextCheck)
			{
				nextCheck = Time.time + 0.8f;
				bool valid = plan.hasCover ? cover.StillUseful(plan, guardApproach) : agent.hasPath;
				if (!valid)
				{
					BeginGuard();
					return;
				}
			}

			Vector3 destination = watching ? plan.peek : plan.stop;
			if ((transform.position - destination).sqrMagnitude > 0.0225f || StillBraking)
			{
				if (!agent.hasPath || agent.isPathStale || agent.pathStatus != NavMeshPathStatus.PathComplete ||
				    Time.time >= deadline)
				{
					cover.RejectHide(destination);
					BeginGuard();
				}
				return;
			}

			if (agent.hasPath) agent.ResetPath();
			if (!watching && !squad.WaitingForRespawn && plan.hasCover && !plan.retreatOnly)
			{
				if (plan.stop != plan.peek && (agent.Raycast(plan.peek, out _) || !MoveTo(plan.peek)))
				{
					BeginGuard();
					return;
				}
				watching = true;
				deadline = Time.time + 1.8f;
				ChooseTravelStance(plan.peek, plan.peekDepth, false);
				return;
			}
			crouchDepth.Value = watching ? plan.peekDepth : plan.hideDepth;
			lean.Value = watching ? plan.lean : Vector3.zero;
		}

		private void Search()
		{
			ResetStance();
			action = Action.Search;
			searchGoal = null;
			previousRemaining = float.PositiveInfinity;
			progressUntil = Time.time + 0.75f;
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

			bool leavingBase = IsInFriendlyBase;
			bool approaching = !target && (leavingBase || BotCover.Range(transform.position, enemyBase) > 3);
			moveSpeed = patrolSpeed * Mathf.Lerp(1.2f, 0.72f, Caution);
			if (approaching && cover.TryPatrol(agent, path, enemyBase, leavingBase,
				    out BotCover.Position waypoint, out float distance))
			{
				searchGoal = waypoint;
				ChooseTactic(BotLearning.Tactic.Approach);
				deadline = Time.time + distance / moveSpeed + 1;
				return;
			}
			Vector3 point = approaching ? enemyBase :
				transform.position + Quaternion.Euler(0, Random.Range(-110f, 110f), 0) * transform.forward * 3;
			if (Approach(point, allowDirect: !approaching, leavingBase: leavingBase)) deadline = Time.time + 2;
			else
			{
				agent.ResetPath();
				if (leavingBase) deadline = Time.time + 0.25f;
			}
		}

		private bool Approach(Vector3 goal, bool allowDirect = true, bool leavingBase = false)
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
			float minimumSpacing = leavingBase ? BotCover.ExitSpacing : 1.8f;
			Vector3 threat = target ? searchHead : enemyBase;
			float range = BotCover.Range(origin, threat);
			float minimumRange = target ? Mathf.Min(4.5f, range) : BotCover.PatrolClearance(range, leavingBase);
			for (int i = allowDirect ? 0 : 1; i < (allowDirect ? 4 : 7); i++)
			{
				Vector3 point = i switch
				{
					0 => goal,
					1 => ahead + side * width,
					2 => ahead - side * width,
					3 => target ? origin + Vector3.ProjectOnPlane(origin - searchHead, Vector3.up).normalized * 1.8f :
						Vector3.MoveTowards(ahead, origin, 1.8f),
					_ => Vector3.MoveTowards(origin, ahead, 1.6f) + side * (i - 5) * 1.25f
				};
				if (!cover.TrySample(origin, point, 1, out NavMeshHit hit)) continue;
				float spacing = squad.Spacing(this, hit.position);
				if (spacing < minimumSpacing || cover.UnsafeStop(hit.position) ||
				    Vector3.Distance(hit.position, origin) < 0.35f || BotCover.Range(hit.position, threat) < minimumRange) continue;
				float value = Mathf.Min(4, spacing) - cover.RouteRisk(origin, hit.position) * 3;
				if (target) value -= BotCover.RangeCost(BotCover.Range(hit.position, searchHead)) +
				                     BotCover.DirectApproachCost(origin, hit.position, searchHead);
				if (i == 1) value += 0.65f;
				if (i >= 3) value -= 3;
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

		private PlayerAvatar NearestClosePlayer(Vector3 center)
		{
			PlayerAvatar nearest = null;
			float best = CloseRange * CloseRange;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!CanEngage(player)) continue;
				float distanceSquared = (player.HeadCenter - center).sqrMagnitude;
				if (distanceSquared > best) continue;
				best = distanceSquared;
				nearest = player;
			}
			return nearest;
		}

		public bool InView(Vector3 point) =>
			Vector3.Dot(pose.LookDirection, (point - Eye).normalized) >= -0.25f;

		public bool CanDetectBullet(Vector3 point, bool incoming) =>
			didStart && cover.Clear(incoming ? Chest : Eye, point);

		private void LookForPlayers()
		{
			using AndroidTrace trace = new("Bot.LookForPlayers");
			const int playersPerScan = 3;
			int total = PlayerAvatar.All.Count;
			Vector3 center = transform.position + Vector3.up * (BotCover.GunHeight * BodyScale);
			Vector3 eye = Eye;
			// Only a rotating scan needs the nearest player picked in advance.
			bool rotating = total > playersPerScan;
			PlayerAvatar nearby = rotating ? NearestClosePlayer(center) : null;
			float nearestSquared = CloseRange * CloseRange;
			PlayerAvatar selected = null;
			bool selectedClose = false;
			Vector3 selectedHead = default;
			float best = float.PositiveInfinity;
			otherThreat = null;
			int index = 0;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				// Keep checking the target while rotating through the rest of the roster.
				if (rotating)
				{
					int offset = (index++ + total - scanIndex % total) % total;
					if (offset >= playersPerScan && player != target && player != nearby &&
					    !(Evading && player == attacker) && !squad.DrawingFire(this, player)) continue;
				}
				if (!CanEngage(player)) continue;
				Vector3 head = player.HeadCenter;
				float distanceSquared = (head - center).sqrMagnitude;
				if (!rotating && distanceSquared <= nearestSquared)
				{
					nearestSquared = distanceSquared;
					nearby = player;
				}
				float radius = close && player == target ? CloseRange + 0.3f : CloseRange;
				bool isClose = distanceSquared <= radius * radius;
				if (!isClose && !(Evading && player == attacker) && !InView(head) &&
				    !squad.DrawingFire(this, player)) continue;
				if (!CanSee(player, eye, head)) continue;
				float distance = Vector3.Distance(eye, head);
				float score = player == target ? distance * (IsFlanking ? 0.35f : 0.7f) : distance;
				if (Evading && player == attacker) score = 0;
				else if (squad.DrawingFire(this, player)) score *= 0.25f;
				else if (!Evading && squad.CanAssist(this, player)) score *= 0.4f;
				bool better = isClose != selectedClose ? isClose : score < best;
				if (!better)
				{
					squad.Report(this, player, head, head);
					otherThreat = head;
					continue;
				}
				if (selected)
				{
					squad.Report(this, selected, selectedHead, selectedHead);
					otherThreat = selectedHead;
				}
				best = score;
				selected = player;
				selectedClose = isClose;
				selectedHead = head;
			}
			scanIndex = total == 0 ? 0 : (scanIndex + playersPerScan) % total;

			bool wasClose = close;
			close = selectedClose || (!selected && nearby);
			if (nearby && !selectedClose && selected) otherThreat = nearby.HeadCenter;
			if (close && IsCrossing) squad.EndCrossing(this, false);
			if (!close && hitPending && attacker && !selected && CanEngage(attacker) &&
			    squad.TryThreat(this, attacker, out BotSquad.Sighting last))
			{
				target = attacker;
				prediction.Remember(last.head, last.time);
				aim = forecastHead = last.head;
				visible = false;
				return;
			}

			if (selected)
			{
				bool switched = selected != target;
				if (switched || !visible)
				{
					if (switched && IsCrossing) squad.EndCrossing(this, false);
					shotsLeft = Random.Range(5, 9);
					nextShot = Mathf.Max(nextShot, Time.time + Random.Range(0.10f, 0.18f));
				}
				prediction.Observe(selectedHead, visible && !switched);
				target = selected;
				forecastHead = prediction.ForecastHead();
				squad.Report(this, selected, selectedHead, forecastHead);
				aim = prediction.LeadShot(NextBlaster.Muzzle);
				if (action == Action.Guard && !Evading && plan.hasCover && !plan.retreatOnly &&
				    (transform.position - plan.peek).sqrMagnitude < 0.04f && cover.StillUseful(plan, selectedHead))
				{
					peeks = ChoosePeeks();
					Step(Action.Peek, plan.peek);
				}
				else if ((switched || (!visible && action == Action.Search) || (close && IsFlanking)) && !CommittedToRoute) Plan();
				visible = true;
			}
			else if (nearby)
			{
				// Proximity gives this bot a bearing without reporting a sighting to the squad.
				bool replan = !wasClose || nearby != target || IsFlanking;
				target = nearby;
				visible = false;
				aim = forecastHead = nearby.HeadCenter;
				prediction.Remember(aim, Time.time);
				if (replan && !CommittedToRoute) Plan();
			}
			else
			{
				if (!ReferenceEquals(target, null) && (!target || !target.IsSpawned || !target.CanInteract ||
				    !target.IsRoundParticipant || target.Team == teamOwner.Team || prediction.Age >= BotPrediction.MemorySeconds))
				{
					target = null;
					if (CommittedToRoute)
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

				TakeReport();
			}
		}

		// A flag run or an escape commits the feet, but the head can still follow a report.
		private void TakeReport()
		{
			if (!squad.TryContact(this, Eye, target ? prediction.LastSeen : float.NegativeInfinity,
				    out BotSquad.Contact contact)) return;
			bool switched = contact.player != target;
			if (CommittedToRoute && target && switched && !contact.gunfire) return;
			if (!switched && contact.noise && !contact.gunfire && (squad.HoldAngle(this) || squad.IsSuppressing(this))) return;
			if (switched && IsCrossing) squad.EndCrossing(this, false);
			target = contact.player;
			prediction.Remember(contact.head, contact.time);
			forecastHead = aim = contact.forecast;
			if (CommittedToRoute) return;
			if (action == Action.Search)
			{
				if (!switched && (contact.head - searchHead).sqrMagnitude <= 1.44f) return;
				if (contact.noise && !contact.gunfire) deadline = 0;
				else Plan();
			}
			else if (switched) Plan();
			else if (contact.gunfire && action == Action.Pinned) Plan();
		}

		private int ChoosePeeks()
		{
			if (squad.LastAlive) return Random.Range(2, 5);
			float stay = squad.HoldBias(target) - Learning.FlankAdvantage();
			return Mathf.Clamp(Mathf.RoundToInt(Random.Range(0.5f, 3.5f) + stay), 1, 3);
		}

		private bool TryRelocate()
		{
			if (close || !target || Time.time < nextFlank || squad.HasPartner(this) || squad.HoldAngle(this) ||
			    squad.DrawingFire(this, target) || otherThreat.HasValue ||
			    !squad.TryThreat(this, target, out BotSquad.Sighting sight)) return false;

			Vector3 head = sight.head;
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
			if (squad.HoldAngle(this) || squad.IsSuppressing(this))
			{
				if (action == Action.Hide && !plan.retreatOnly)
				{
					peeks = Mathf.Max(1, peeks);
					deadline = Time.time;
				}
				if (action == Action.Search && !RecentlyFired) Plan();
				return;
			}
			if (close) return;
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
			if (preparingShot && plan.hasCover && !assist && (!engaged || visible || RecentlyFired)) return;
			if (!squad.CanPush(this)) return;
			bool advance = assist || (engaged && Time.time - lastFired > 0.55f && !visible);
			if (!squad.TryFlankOrder(this, out Vector3 head, out Vector3 front, out Vector3 side))
			{
				if (!squad.TryThreat(this, target, out BotSquad.Sighting sight)) return;
				head = sight.head;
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
			if (cover.TryFlank(agent, head, front, side, advance, out BotCover.Position destination,
			        requireCover: visible || (plan.hasCover && action != Action.Search)))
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
			bool recent = squad.TryThreat(this, target, out BotSquad.Sighting sight);
			bool lostAngle = recent ? (sight.head - flankHead).sqrMagnitude > 6.25f : !plan.hasCover;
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
			bool supporting = squad.HoldAngle(this) || squad.IsSuppressing(this);
			prefiring = false;
			bool protectedShot = action == Action.Fire && plan.hasCover && Time.time < deadline;
			bool pushing = IsFlanking || (agent.hasPath && (action is Action.Search or Action.Move));
			bool canPrefire = !visible && !close && !Evading && action is not (Action.Hide or Action.Return) &&
			                  (pushing || RecentlyFired || supporting || action is Action.Peek or Action.Fire or Action.Plan or Action.Pinned);
			if (target && CanEngage(target) && (protectedShot || canPrefire) &&
			    squad.TryThreat(this, target, out BotSquad.Sighting sight))
			{
				Vector3 last = sight.head;
				Vector3 forecast = sight.forecast;
				bool anticipate = pushing && squad.ReturnBias(target) < 0.3f;
				if (anticipate && action == Action.Search && searchHead == last && (forecast - last).sqrMagnitude < 0.04f)
					forecast = searchAim;
				Vector3 point = visible ? prediction.Head : cover.SuppressionPoint(Eye, last, forecast, anticipate);
				// A teammate's newer sighting can be behind the wall on this side of the crossing.
				if (!visible && squad.LastOpening(this) is Vector3 lastOpening &&
				    (lastOpening - last).sqrMagnitude < 4 && !cover.Clear(Eye, point))
					point = lastOpening;
				if ((!protectedShot || (!ExposedTo(last) && !ExposedTo(point))) && CanSee(target, Eye, point) &&
				    cover.TryReach(Gun, point, lean.Value, out Vector3 hold))
				{
					if (protectedShot && supporting)
						deadline = Mathf.Max(deadline, Time.time + 0.55f);
					if (!visible)
					{
						prefiring = true;
						aim = point;
						if (shotsLeft <= 0) shotsLeft = Random.Range(4, 7);
					}
					RaiseWeapons(point, hold);
					return;
				}
			}

			if (visible && cover.TryReach(Gun, prediction.Head, lean.Value, out Vector3 extension))
				RaiseWeapons(prediction.Head, extension);
			else LowerWeapons();
		}

		private void LowerWeapons()
		{
			aimPoint.Value = target ? aim : Vector3.zero;
			reach.Value = Vector3.zero;
			if (leftBlaster != null) leftReach.Value = Vector3.zero;
		}

		private void RaiseWeapons(Vector3 point, Vector3 hold)
		{
			aimPoint.Value = visible && (aim == point || cover.Clear(Gun + hold, aim)) ? aim : point;
			if (leftBlaster == null)
			{
				reach.Value = hold;
				return;
			}

			Vector3 right = Vector3.Cross(Vector3.up, point - Gun).normalized;
			if (right == Vector3.zero) right = transform.right;
			Vector3 other = Vector3.Reflect(hold, right);
			if (!cover.ClearShot(Gun, other, point)) other = Vector3.zero;
			bool left = Vector3.Dot(hold, transform.right) < 0;
			reach.Value = left ? other : hold;
			leftReach.Value = left ? hold : other;
		}

		private bool CanSee(PlayerAvatar player, Vector3 from, Vector3 point) =>
			ClearLine(from, point, player.HeadTransform);

		private bool ClearLine(Vector3 from, Vector3 point, Transform allowed = null)
		{
			if (Physics.Linecast(point, from, BotCover.ObstacleMask, QueryTriggerInteraction.Ignore)) return false;
			if (!Physics.Linecast(from, point, out RaycastHit hit, Physics.DefaultRaycastLayers,
				    QueryTriggerInteraction.Ignore)) return true;
			Transform first = hit.collider.transform;
			if (!first.IsChildOf(transform)) return allowed && first.IsChildOf(allowed);

			// A hand or shoulder can be between the eyes, gun and muzzle.
			Vector3 ray = point - from;
			int count = Physics.RaycastNonAlloc(from, ray, sightHits, ray.magnitude,
				Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
			if (count == sightHits.Length) return false;
			float nearest = float.PositiveInfinity;
			Transform blocker = null;
			for (int i = 0; i < count; i++)
			{
				RaycastHit candidate = sightHits[i];
				if (candidate.distance >= nearest) continue;
				Transform obstacle = candidate.collider.transform;
				if (obstacle.IsChildOf(transform)) continue;
				nearest = candidate.distance;
				blocker = obstacle;
			}
			return !blocker || (allowed && blocker.IsChildOf(allowed));
		}

		private BotBlaster NextBlaster => leftBlaster != null && leftReach.Value != Vector3.zero &&
			(reach.Value == Vector3.zero || lastBlaster == primary) ? leftBlaster : primary;

		private void TryFire()
		{
			using AndroidTrace trace = new("Bot.TryFire");
			// A blocked shot waits for this bot's next planning turn before repeating the sight checks.
			waitingToRetryShot = true;
			bool rightReady = reach.Value != Vector3.zero && primary.Raised;
			bool leftReady = leftBlaster != null && leftReach.Value != Vector3.zero && leftBlaster.Raised;
			if ((!rightReady && !leftReady) || !target || !CanEngage(target)) return;

			if (!visible && (!prefiring || action is Action.Return or Action.Hide ||
			    !squad.TryThreat(this, target, out _))) return;
			// Unseen shots use the estimated opening even if the player has already moved away.
			Vector3 head = visible ? target.HeadCenter : aimPoint.Value;
			Vector3 eye = Eye;
			if (Vector3.Angle(pose.LookDirection, head - eye) > 15 || !CanSee(target, eye, head)) return;
			if (action == Action.Fire && ExposedTo(head))
			{
				Retreat();
				if (!visible) return;
			}
			bool both = rightReady && leftReady;
			BotBlaster blaster = both ? NextBlaster : leftReady ? leftBlaster : primary;
			if (!TryShoot(blaster, head, out bool blocked))
			{
				BotBlaster alternate = blaster == primary ? leftBlaster : primary;
				bool alternateBlocked = true;
				if (!both || !TryShoot(alternate, head, out alternateBlocked))
				{
					if (blocked && alternateBlocked && action == Action.Fire &&
					    squad.IsSuppressing(this) && !squad.HoldAngle(this)) Retreat();
					return;
				}
				blaster = alternate;
			}

			waitingToRetryShot = false;
			lastBlaster = blaster;
			lastFiredAt = target;
			lastFired = Time.time;
			if (SyncBus.MayHaveRemotePeers) FireRpc(blaster == leftBlaster);
			else PlayFire(blaster == leftBlaster);
			if (--shotsLeft > 0)
			{
				nextShot = Time.time + (both ? 0.067f : 0.1f);
				return;
			}

			bool supporting = squad.IsSuppressing(this) || squad.HoldAngle(this);
			bool press = supporting || squad.LastAlive;
			shotsLeft = press ? Random.Range(6, 10) : Random.Range(4, 8);
			float pause = press ? Random.Range(0.12f, 0.22f) : Random.Range(0.24f, 0.4f);
			nextShot = Time.time + pause;
			if (action == Action.Fire && plan.hasCover && !press && visible) deadline = Time.time;
		}

		private bool TryShoot(BotBlaster blaster, Vector3 head, out bool blocked)
		{
			blocked = false;
			if (blaster == lastBlaster && Time.time < lastFired + 0.1f) return false;
			Vector3 muzzle = blaster.Muzzle;
			Vector3 forward = blaster.Forward;
			if (Vector3.Dot(forward, head - muzzle) <= 0) return false;
			Vector3 pivot = blaster.WeaponPivot;
			blocked = !ClearLine(Gun, pivot) || !ClearLine(pivot, muzzle) || !CanSee(target, muzzle, head);
			if (blocked) return false;

			Vector3 shot = visible ? head + (aimPoint.Value - prediction.Head) : head;
			if (shot != head && !CanSee(target, muzzle, shot)) shot = head;
			Vector3 direction = shot - muzzle;
			if (Vector3.Angle(forward, direction) > 8) return false;
			bool moving = agent.velocity.sqrMagnitude > 0.25f;
			float settled = visible ? Mathf.InverseLerp(0.1f, 0.6f, prediction.SteadySeconds) : 0;
			float dispersion = moving ? Mathf.Lerp(0.08f, 0.045f, settled) : Mathf.Lerp(0.05f, 0.018f, settled);
			Vector3 spread = Random.insideUnitSphere * (direction.magnitude * dispersion);
			if ((!visible || squad.IsSuppressing(this) || squad.HoldAngle(this)) &&
			    !CanSee(target, muzzle, shot + spread)) return false;
			ushort shotId = bullets.Fire(bulletPrefab, new Ray(muzzle, direction + spread), firingBot: transform);
			Learning.Fire(RecordAttempt(), shotId, target, transform.position, visible);
			return true;
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void FireRpc(bool left) => PlayFire(left);

		private void PlayFire(bool left)
		{
			if (PlayerHeadsetStatus.LocalViewAligned) (left ? leftBlaster : primary).Visual.PlayFire();
		}

		public void Damage(IDamageable.Data data)
		{
			if (IsSpawned) DamageRpc(new ProjectileHit { damage = data, position = transform.InverseTransformPoint(Chest) });
		}

		public bool UseSurfaceImpact => false;

		public void ReceiveProjectileHit(ProjectileHit hit)
		{
			if (!IsSpawned) return;
			// Each peer sees a slightly different point along the bot's run.
			Vector3 point = hit.position;
			hit.position = transform.InverseTransformPoint(point);
			DamageRpc(hit);
			IDamageable.NotifyDamageDealt(point, this, hit.damage);
		}

		[Rpc(SendTo.Owner)]
		private void DamageRpc(ProjectileHit hit, RpcParams rpc = default)
		{
			if (!IsSpawned || !IsOwner || !SyncBus.IsAuthority || Health <= 0 || MatchReferee.State != MatchState.Playing)
				return;
			IDamageable.Data data = hit.damage;
			if (rpc.Receive.SenderClientId != data.playerID || !float.IsFinite(data.damage) || data.damage <= 0)
				return;
			if (!PlayerAvatar.All.TryGetValue(data.playerID, out PlayerAvatar shooter) || !shooter.IsRoundParticipant ||
			    shooter.Team == teamOwner.Team)
				return;

			health.Value = Mathf.Max(0, Health - MatchReferee.Settings.ApplyDamageMultiplier(data.damage));
			Learning.TakeDamage(RecordAttempt(), transform.position, Health <= 0);
			squad.ReportHit(shooter, this, hit.direction);
			if (Health > 0)
			{
				ShowHitRpc(hit);
				attacker = shooter;
				hitPosition = transform.position;
				hitPending = true;
				nextSight = 0;
				stayLowUntil = Time.time + 1.8f;
				lean.Value = Vector3.zero;
				prefiring = false;
				if (!visible) LowerWeapons();
				if (action != Action.Evade) crouchDepth.Value = BotCover.Duck;
				return;
			}
			Vector3? failedCover = Reserved is BotCover.Position spot && spot.hasCover &&
			                       (spot.stop - transform.position).sqrMagnitude < 3 ? spot.stop : null;
			squad.ReportLoss(this, shooter, transform.position, previousStep, failedCover);
			BreakApartRpc(hit, agent.isOnNavMesh ? agent.velocity : Vector3.zero);
			NetworkObject.Despawn();
			MatchReferee.Instance.Score(shooter.Team, MatchReferee.Settings.pointsPerKill, shooter);
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void ShowHitRpc(ProjectileHit hit) => ShowHit(hit);

		private Vector3 ShowHit(ProjectileHit hit)
		{
			hit.position = hit.position.sqrMagnitude < 9 ? transform.TransformPoint(hit.position) : Chest;
			BulletPool.Instance.ShowHit(hit);
			return hit.position;
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void BreakApartRpc(ProjectileHit hit, Vector3 velocity)
		{
			if (!PlayerHeadsetStatus.LocalViewAligned) return;
			hit.position = ShowHit(hit);
			BulletPool.Instance.ShowDeath(hit);
			BotDebris debris = Instantiate(debrisPrefab, stance.position, Quaternion.identity);
			debris.Scatter(stance, helmet, hit.position, velocity, NetworkObjectId);
		}
	}
}
