using System;
using Anaglyph.LaserTag.NPCs;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.Serialization;

namespace Anaglyph.LaserTag.Matches
{
	[Flags]
	public enum WinCondition : byte
	{
		None = 0b00000000,
		Timer = 0b00000001,
		ReachScore = 0b00000010
	}

	public enum RespawnCondition : byte
	{
		Timer,     // wait out respawnSeconds, then respawn anywhere
		InBases,   // wait out respawnSeconds, then respawn in a friendly base
		NextRound  // stay dead until mustering for the next round
	}

	public enum MatchState : byte
	{
		NotPlaying,
		Mustering,
		Countdown,
		Playing,
		RoundBreak
	}

	[Serializable]
	public struct MatchSettings
	{
		public const float MaxHealth = 100;
		public const int MinBots = 1, MaxBots = 10;

		public bool teams;
		[FormerlySerializedAs("spawnBots"), FormerlySerializedAs("extraBots")]
		public byte botCount;
		public RespawnCondition respawnCondition;
		public float respawnSeconds;
		public float healthRegenPerSecond;
		public float damageMultiplier;

		public byte pointsPerKill;
		public byte pointsPerSecondHoldingPoint;
		public byte pointsPerFlagCapture;

		public WinCondition winCondition;
		public int roundTimeSeconds;
		public short scoreTarget;

		/// <summary>Zero rounds means the match runs until somebody ends it.</summary>
		public byte numRounds;

		/// <summary>A zero multiplier means the settings were never filled in, not "no damage".</summary>
		public readonly float ApplyDamageMultiplier(float damage)
		{
			return damage * (damageMultiplier == 0 ? 1 : damageMultiplier);
		}

		public readonly bool CheckWinByTimer() => (winCondition & WinCondition.Timer) != 0;

		public readonly bool CheckWinByScore()
		{
			return winCondition.HasFlag(WinCondition.ReachScore);
		}

		public readonly bool HasInfiniteRounds()
		{
			return numRounds == 0;
		}

		/// <summary>Only meaningful for a finite match; check <see cref="HasInfiniteRounds"/> first.</summary>
		public readonly int GetNumRounds()
		{
			return Mathf.Max(1, numRounds);
		}

		public static MatchSettings DemoGame()
		{
			return new MatchSettings
			{
				teams = true,
				botCount = 3,
				respawnCondition = RespawnCondition.NextRound,
				respawnSeconds = 3,
				healthRegenPerSecond = 5,
				damageMultiplier = 1,

				pointsPerKill = 1,
				pointsPerSecondHoldingPoint = 1,
				pointsPerFlagCapture = 0,

				winCondition = WinCondition.ReachScore,
				roundTimeSeconds = 60 * 2,
				scoreTarget = 10,
				numRounds = 3
			};
		}

		public static MatchSettings Lobby()
		{
			return new MatchSettings
			{
				teams = false,
				respawnCondition = RespawnCondition.Timer,
				respawnSeconds = 5,
				healthRegenPerSecond = 5,
				damageMultiplier = 1,

				pointsPerKill = 0,
				pointsPerSecondHoldingPoint = 0,
				pointsPerFlagCapture = 0,

				winCondition = WinCondition.None,
				roundTimeSeconds = 0,
				numRounds = 1
			};
		}
	}

	/// <summary>
	/// Manages 'matches' i.e. games and game mode settings.
	/// A match is one or more rounds; scores reset every round while
	/// round wins accumulate for the whole match.
	/// Singleton class
	/// </summary>
	public class MatchReferee : MonoBehaviour
	{
		public static MatchReferee Instance { get; private set; }

		public const float CountdownSeconds = 3;
		public const float RoundBreakSeconds = 5;


		private struct ScoreMsg
		{
			public ulong scorer;
			public float roundStarted;
			public int points;
			public byte team;
		}

		// ALWAYS change state LAST after other match related variables.
		// You wouldn't want e.g. scores or timer not reset before a match begins!
		private static readonly SyncVariable<MatchState> stateSync = new("match.state");

		private static readonly SyncVariable<MatchSettings> settingsSync =
			new("match.settings", MatchSettings.Lobby());

		private static readonly SyncVariable<float> startTimeSync = new("match.startTime");
		private static readonly SyncVariable<int> roundsPlayedSync = new("match.roundsPlayed");
		private static readonly SyncVariable<bool> botSpawnBlockedSync = new("match.botSpawnBlocked");
		private static readonly SyncList<int> teamScoresSync = new("match.scores", new int[Teams.NumTeams]);
		private static readonly SyncList<int> roundWinsSync = new("match.roundWins", new int[Teams.NumTeams]);
		private static readonly SyncEvent<ScoreMsg> scoreEvent = new("match.score", EventRoute.ToAuthority);

		public static MatchState State => stateSync.Value;
		/// <summary>Whether shots may be fired: in a round, or with no match on.</summary>
		public static bool WeaponsAreLive => State is MatchState.NotPlaying or MatchState.Playing;
		public static MatchSettings Settings => settingsSync.Value;
		public static float TimeRoundStarted => startTimeSync.Value;
		public static int RoundsPlayed => roundsPlayedSync.Value;
		public static bool BotSpawnBlocked
		{
			get => botSpawnBlockedSync.Value;
			internal set => botSpawnBlockedSync.Value = value;
		}

		public static event Action<bool, bool> BotSpawnBlockedChanged
		{
			add => botSpawnBlockedSync.Changed += value;
			remove => botSpawnBlockedSync.Changed -= value;
		}

		// 1-based round number for display; a finite match clamps so its final
		// round reads e.g. "3/3" while the results show, not "4/3"
		public static int CurrentRound => Settings.HasInfiniteRounds()
			? RoundsPlayed + 1
			: Mathf.Min(RoundsPlayed + 1, Settings.GetNumRounds());

		private float ServerTime => SharedNetworkTime.TimeAsFloat;

		public static int GetTeamScore(byte team)
		{
			return team < teamScoresSync.Count ? teamScoresSync[team] : 0;
		}

		public static int GetTeamRoundWins(byte team)
		{
			return team < roundWinsSync.Count ? roundWinsSync[team] : 0;
		}

		public static event Action<MatchState> StateChanged = delegate { };
		public static event Action MatchFinished = delegate { };
		public static event Action RoundFinished = delegate { };
		public static event Action<string> TimerTextChanged = delegate { };
		public static event Action<byte, int> TeamScored = delegate { };
		public static event Action<byte, int> TeamWonRound = delegate { };

		private readonly int[] lastScores = new int[Teams.NumTeams];
		private readonly int[] lastRoundWins = new int[Teams.NumTeams];
		private int lastTimerSeconds = int.MinValue;
		private float roundBreakEndsAt;
		private BotSpawner botSpawner;
		public byte BotTeam { get; private set; }

		private EnvNavMesher navMesher;
		private PlayerAvatar waitingForAlignment;
		public Vector3? BaseGuideOrigin { get; private set; }
		public event Action BaseGuideOriginChanged = delegate { };

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Init()
		{
			Instance = null;
			StateChanged = delegate { };
			MatchFinished = delegate { };
			RoundFinished = delegate { };
			TimerTextChanged = delegate { };
			TeamScored = delegate { };
			TeamWonRound = delegate { };
			// endpoint values reset when the instance re-registers them in Awake
		}

		private void Awake()
		{
			Instance = this;

			botSpawner = GetComponent<BotSpawner>();

			settingsSync.Register();
			startTimeSync.Register();
			roundsPlayedSync.Register();
			botSpawnBlockedSync.Register();
			teamScoresSync.Register();
			roundWinsSync.Register();
			stateSync.Register();
			scoreEvent.Register();

			stateSync.Changed += OnStateChanged;
			settingsSync.Changed += OnSettingsChanged;
			teamScoresSync.Changed += OnScoresChanged;
			roundWinsSync.Changed += OnRoundWinsChanged;
			scoreEvent.Received += OnScoreSubmitted;
			SyncBus.AuthorityChanged += OnAuthorityChanged;

			botSpawner.enabled = false;
		}

		private void Start()
		{
			navMesher = EnvNavMesher.Instance;
			SubscribeToRoster();
		}

		private void OnEnable()
		{
			if (didStart) SubscribeToRoster();
		}

		private void SubscribeToRoster()
		{
			PlayerAvatar.RosterChanged += HandleRosterChange;
			SyncBus.Deactivated += botSpawner.ForgetHistory;
			UpdateBotsAndNavigation();
		}

		private void OnDisable()
		{
			if (!didStart) return;
			PlayerAvatar.RosterChanged -= HandleRosterChange;
			SyncBus.Deactivated -= botSpawner.ForgetHistory;
			StopWaitingForAlignment();
		}

		private void HandleRosterChange(PlayerAvatar player) => UpdateBotsAndNavigation();

		private void OnDestroy()
		{
			stateSync.Changed -= OnStateChanged;
			settingsSync.Changed -= OnSettingsChanged;
			teamScoresSync.Changed -= OnScoresChanged;
			roundWinsSync.Changed -= OnRoundWinsChanged;
			scoreEvent.Received -= OnScoreSubmitted;
			SyncBus.AuthorityChanged -= OnAuthorityChanged;

			scoreEvent.Unregister();
			stateSync.Unregister();
			roundWinsSync.Unregister();
			teamScoresSync.Unregister();
			botSpawnBlockedSync.Unregister();
			roundsPlayedSync.Unregister();
			startTimeSync.Unregister();
			settingsSync.Unregister();
		}

		// ---- any-peer commands -------------------------------------------------

		// Settings land before the state flips everywhere: both requests ride the
		// same sequenced channel through the authority.
		public void QueueMatch(MatchSettings settings)
		{
			settingsSync.Request(settings);
			stateSync.Request(MatchState.Mustering);
		}

		public void EndMatch()
		{
			stateSync.Request(MatchState.NotPlaying);
		}

		// Called by whoever detects the scoring (kill, point held, flag capture);
		// only the authority receives it and accumulates into the replicated list.
		public void Score(byte team, int points, PlayerAvatar scorer = null)
		{
			if (State != MatchState.Playing || team == 0 || points <= 0) return;
			scoreEvent.Raise(new ScoreMsg
			{
				scorer = scorer != null ? scorer.OwnerClientId : ulong.MaxValue,
				roundStarted = TimeRoundStarted,
				points = points,
				team = team
			});
		}

		// ---- authority reactions -------------------------------------------------

		private void OnScoreSubmitted(ulong sender, ScoreMsg msg)
		{
			if (State != MatchState.Playing || msg.roundStarted != TimeRoundStarted) return;
			if (msg.team == 0 || msg.team >= Teams.NumTeams || msg.points <= 0) return;

			teamScoresSync.Set(msg.team, GetTeamScore(msg.team) + msg.points);
			if (PlayerAvatar.All.TryGetValue(msg.scorer, out PlayerAvatar scorer) &&
			    scorer.IsRoundParticipant && scorer.Team == msg.team)
				scorer.CreditScoreRpc(msg.points, msg.roundStarted);

			if (Settings.CheckWinByScore() && GetTeamScore(msg.team) >= Settings.scoreTarget)
				EndRound(msg.team);
		}

		// Close out the current round, then either muster the next one or finish
		// the match. Winner 0 means a draw: nobody gets the round.
		private void EndRound(byte winningTeam)
		{
			if (!SyncBus.IsAuthority || State != MatchState.Playing) return;

			if (winningTeam != 0 && winningTeam < Teams.NumTeams)
				roundWinsSync.Set(winningTeam, GetTeamRoundWins(winningTeam) + 1);

			roundsPlayedSync.Value = RoundsPlayed + 1;

			// state changes LAST, as always
			if (!Settings.HasInfiniteRounds() && RoundsPlayed >= Settings.GetNumRounds())
				stateSync.Value = MatchState.NotPlaying;
			else
				stateSync.Value = MatchState.RoundBreak;
		}

		// Everyone has to be in a base to start, and to stay there for the whole
		// countdown.
		private static bool AllPlayersInBase()
		{
			bool anyParticipating = false;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!player.IsParticipating) continue;
				anyParticipating = true;
				if (!player.HasSpatialPresence || !player.IsInBase)
					return false;
			}

			return anyParticipating;
		}

		private bool TryGetRoundWinner(out byte winner)
		{
			if (BotTeam == 0) return TryGetEliminationWinner(out winner);

			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!player.IsRoundParticipant || !player.IsAlive) continue;
				winner = player.Team;
				return botSpawner.Eliminated;
			}

			winner = botSpawner.Eliminated ? (byte)0 : BotTeam;
			return true;
		}

		// A round is decided by elimination once every living player is on one
		// team and somebody from another team is dead. Everybody dead is a draw.
		private static bool TryGetEliminationWinner(out byte winner)
		{
			winner = 0;

			bool anyParticipant = false;
			bool anyAlive = false;
			byte aliveTeam = 0;

			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!player.IsRoundParticipant) continue;
				anyParticipant = true;
				if (!player.IsAlive) continue;

				if (!anyAlive)
				{
					anyAlive = true;
					aliveTeam = player.Team;
				}
				else if (player.Team != aliveTeam)
				{
					return false; // two or more teams still standing
				}
			}

			if (!anyParticipant) return false;
			if (!anyAlive) return true; // mutual elimination: draw

			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
				if (player.IsRoundParticipant && player.Team != aliveTeam)
				{
					winner = aliveTeam;
					return true;
				}

			return false; // only one team in the match; nobody to eliminate
		}

		// A timed-out round goes to the leading team. Without a leader, a team that
		// only had to defend its flags has held them and wins; otherwise it is a draw.
		private static byte GetTimeoutWinner()
		{
			byte leader = GetRoundLeader();
			if (leader != 0 || Settings.pointsPerFlagCapture == 0) return leader;

			return MapRequirements.TeamDefendingTheOnlyFlags;
		}

		// Zero when the top score is shared.
		private static byte GetRoundLeader()
		{
			byte leader = 0;
			int best = 0;

			for (byte team = 1; team < Teams.NumTeams; team++)
			{
				int score = GetTeamScore(team);

				if (score > best)
				{
					best = score;
					leader = team;
				}
				else if (score == best)
				{
					leader = 0;
				}
			}

			return leader;
		}

		private void ResetScores()
		{
			if (!SyncBus.IsAuthority) return;

			for (byte i = 0; i < Teams.NumTeams; i++)
				if (GetTeamScore(i) != 0)
					teamScoresSync.Set(i, 0);
		}

		private void ResetRoundWins()
		{
			if (!SyncBus.IsAuthority) return;

			for (byte i = 0; i < Teams.NumTeams; i++)
				if (GetTeamRoundWins(i) != 0)
					roundWinsSync.Set(i, 0);
		}

		// ---- every-peer reactions ------------------------------------------------

		private void OnScoresChanged(SyncList<int>.EventData eventData)
		{
			for (byte i = 0; i < Teams.NumTeams; i++)
			{
				int score = GetTeamScore(i);
				if (score == lastScores[i]) continue;

				int delta = score - lastScores[i];
				lastScores[i] = score;
				TeamScored.Invoke(i, delta);
			}
		}

		private void OnRoundWinsChanged(SyncList<int>.EventData eventData)
		{
			for (byte i = 0; i < Teams.NumTeams; i++)
			{
				int wins = GetTeamRoundWins(i);
				if (wins == lastRoundWins[i]) continue;

				lastRoundWins[i] = wins;
				TeamWonRound.Invoke(i, wins);
			}
		}

		private void OnSettingsChanged(MatchSettings old, MatchSettings settings)
		{
			UpdateBotsAndNavigation();
		}

		private void OnAuthorityChanged(bool isAuthority)
		{
			if (!isAuthority) botSpawner.ForgetHistory();
			UpdateBotsAndNavigation();
		}

		private static byte FindEmptyTeam()
		{
			byte occupied = 0;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!player.IsRoundParticipant) continue;
				if (occupied != 0 && occupied != player.Team) return 0;
				occupied = player.Team;
			}

			return occupied switch
			{
				Teams.Red => Teams.Blue,
				Teams.Blue => Teams.Red,
				_ => 0
			};
		}

		private void UpdateBotsAndNavigation()
		{
			if (!didStart || !isActiveAndEnabled) return;

			BotTeam = State == MatchState.NotPlaying ? (byte)0 : FindEmptyTeam();
			bool simulateBots = BotTeam != 0 && SyncBus.IsAuthority;
			bool playing = simulateBots && State == MatchState.Playing;
			if (playing)
				botSpawner.SetRoster(BotTeam, Mathf.Clamp((int)Settings.botCount, MatchSettings.MinBots, MatchSettings.MaxBots));
			botSpawner.enabled = playing;

			Vector3? origin = GetBaseGuideOrigin();
			navMesher.enabled = simulateBots || origin.HasValue;
			if (origin == BaseGuideOrigin) return;
			BaseGuideOrigin = origin;
			BaseGuideOriginChanged.Invoke();
		}

		private Vector3? GetBaseGuideOrigin()
		{
			StopWaitingForAlignment();
			PlayerAvatar local = PlayerAvatar.Local;
			if (State == MatchState.NotPlaying || local == null || !local.IsParticipating || local.Team != 0)
				return null;

			if (BaseGuideOrigin.HasValue || State is not (MatchState.Mustering or MatchState.Playing))
				return BaseGuideOrigin;

			if (local.HasSpatialPresence) return LocalRig.Instance.Head.position;

			waitingForAlignment = local;
			local.SpatialPresenceChanged += HandleAlignmentChange;
			return null;
		}

		private void HandleAlignmentChange(bool present)
		{
			if (present) UpdateBotsAndNavigation();
		}

		private void StopWaitingForAlignment()
		{
			if (waitingForAlignment != null)
				waitingForAlignment.SpatialPresenceChanged -= HandleAlignmentChange;
			waitingForAlignment = null;
		}

		private void OnStateChanged(MatchState old, MatchState state)
		{
			// a fresh match begins: round history belongs to the previous one
			if (SyncBus.IsAuthority && old == MatchState.NotPlaying && state == MatchState.Mustering)
			{
				roundsPlayedSync.Value = 0;
				ResetRoundWins();
			}

			if (old == MatchState.Playing)
			{
				if (state == MatchState.NotPlaying)
					MatchFinished.Invoke();
				else
					RoundFinished.Invoke();
			}

			UpdateBotsAndNavigation();

			StateChanged.Invoke(state);

			switch (state)
			{
				case MatchState.NotPlaying:
					if (SyncBus.IsAuthority)
						settingsSync.Value = MatchSettings.Lobby();
					break;

				case MatchState.Mustering:
					ResetScores();
					PlayerAvatar.Local?.ResetScoreLocally();
					UpdateTimerText(Settings.roundTimeSeconds);
					break;

				case MatchState.Playing:
					PlayerAvatar.Local?.ResetScoreLocally();
					break;

				case MatchState.RoundBreak:
					roundBreakEndsAt = Time.time + RoundBreakSeconds;
					break;
			}
		}

		// SyncVariable broadcasts after its change handlers return. Advancing inside
		// a handler would send the next phase to other headsets before this one.
		private void Update()
		{
			switch (State)
			{
				case MatchState.Mustering:
					if (!SyncBus.IsAuthority || !AllPlayersInBase()) return;
					ResetScores();
					startTimeSync.Value = ServerTime + CountdownSeconds;
					stateSync.Value = MatchState.Countdown;
					break;

				case MatchState.Countdown:
					if (!SyncBus.IsAuthority) return;
					if (!AllPlayersInBase())
						stateSync.Value = MatchState.Mustering;
					else if (ServerTime >= TimeRoundStarted)
						stateSync.Value = MatchState.Playing;
					break;

				case MatchState.Playing:
					if (Settings.CheckWinByTimer())
					{
						float timeLeft = GetTimeLeft();
						UpdateTimerText(timeLeft);

						if (SyncBus.IsAuthority && timeLeft <= 0)
						{
							EndRound(GetTimeoutWinner());
							return;
						}
					}

					if (SyncBus.IsAuthority && Settings.respawnCondition == RespawnCondition.NextRound
					    && TryGetRoundWinner(out byte winner))
						EndRound(winner);
					break;

				case MatchState.RoundBreak:
					if (SyncBus.IsAuthority && Time.time >= roundBreakEndsAt)
						stateSync.Value = MatchState.Mustering;
					break;
			}
		}

		private void UpdateTimerText(float seconds)
		{
			int rounded = Mathf.RoundToInt(seconds);
			if (rounded == lastTimerSeconds) return;

			lastTimerSeconds = rounded;
			TimeSpan span = TimeSpan.FromSeconds(rounded);
			TimerTextChanged.Invoke(span.ToString(@"m\:ss"));
		}

		public float GetTimeElapsed()
		{
			return ServerTime - TimeRoundStarted;
		}

		public float GetTimeLeft()
		{
			float timeLeft;

			switch (State)
			{
				case MatchState.NotPlaying:
					timeLeft = 0;
					break;
				case MatchState.Playing:
					float endTime = TimeRoundStarted + Settings.roundTimeSeconds;
					timeLeft = Mathf.Max(0, endTime - ServerTime);
					break;
				default:
					timeLeft = Settings.roundTimeSeconds;
					break;
			}

			return timeLeft;
		}
	}
}
