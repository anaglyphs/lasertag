#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR;
using Anaglyph.XR.SharedSpaces;
using Anaglyph.XR.VisualLocalization;
using ParrelSync;
using UnityEditor;
using UnityEngine;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>
	/// Two players in XR Simulation: the main editor hosts, a ParrelSync clone of the project joins as
	/// Player 2, and both walk tours of the room (<see cref="SimLoopTest"/>) with their tracking
	/// drifting, for as long as asked. Player 2 starts beside the host and stays near it until
	/// it has found the host's frame, as players who know to look around the same places would.
	/// <see cref="Launch"/> does all of it from edit mode, in and
	/// out of play mode, and closes Player 2 again unless a queued run follows (<see cref="Queue(IEnumerable{RunSettings})"/>). Being a full editor Player 2 has Burst, which
	/// Multiplayer Play Mode's virtual players never get. The joiners can be virtual players all the same
	/// (<see cref="RunSettings.virtualPlayers"/>), which is the only way to a third player or an operator host.
	///
	/// Ground truth: each player's simulated room stands where its tracking really is in its world.
	/// So one player's head, taken into its own room and back out through the other player's, is
	/// where the other player should see it, and the distance from there to where it does see it is
	/// the head offset the shared alignment exists to remove. Each player logs once a second to
	/// Logs/TwoPlayerTest/&lt;time&gt;/, and the host adds summary.txt when the run ends.
	///
	/// <see cref="SimEnvironmentRigFollower"/> must be enabled on the simulator prefab, or the room
	/// stands still and every offset reads 0.
	///
	/// unity-mcp can attach to the clone while it is open, and from there <see cref="Launch"/>
	/// refuses. Closing Player 2 at the end of a run gives it back. <see cref="LastSummary"/> reads
	/// from either editor.
	/// </summary>
	[InitializeOnLoad]
	public static partial class TwoPlayerTest
	{
		private const string Menu = "Lasertag/Two Player Test/";
		private const string RunningKey = "Anaglyph.TwoPlayerTest.Running";
		private const string SettingsKey = "Anaglyph.TwoPlayerTest.Settings";
		// a run left behind by a crash stops counting this long after it should have ended
		private const double RunGrace = 600;
		// opening the clone can take most of that, and the clone must still see the run when it's up
		private const float LaunchTimeout = 480f;
		private const double MaxSampleGap = 1.2;
		public const int MapNone = 0, MapBuild = 1, MapUse = 2, MapGrow = 3;
		private const string SavedMapProduct = "Lasertag";
		// Player 2 aims this far around the host, and picks a new aim once the host is this far from the last one
		private const float FollowRadius = 3f, FollowSlack = 4f;
		private const float MetersBesideHostAtStart = 1f;
		private const double FollowCheckSeconds = 1;
		// an aligned Player 2 whose head is this far from where the host's world has it is in the wrong place, not drifting
		private const float MisalignedMeters = 1f, MisalignedDegrees = 5f;
		// a phone's wide camera in landscape, as ARKit and ARCore frame it, held at arm's length below the eyes
		private const float PhoneHorizontalFov = 64f, PhoneAspect = 4f / 3f, PhoneBelowEyes = 0.15f;

		/// <summary>One run's settings, as <see cref="Launch(float, bool, int, int, float, float, int, float, float, float, bool, float)"/> describes them.</summary>
		[Serializable]
		public class RunSettings
		{
			/// <summary>The XR Simulation environment: a prefab path, or part of one (<see cref="SimEnvironmentSetting.TryFind"/>). Empty keeps the current one.</summary>
			public string environment = "";
			public float minutes = 10;
			public bool graph = true;
			public int seed;
			public int stops = 6;
			public float spacing = 6f;
			public float speed;
			public int map = MapNone;
			public bool record;
			public float recenterAt;
			public float misjoinDegrees;
			public float misjoinUncheckedSeconds;
			public float speedup;
			/// <summary>
			/// Above 0: Player 2 doesn't trail the host. It walks, taking no camera frames, to a spot on its
			/// floor this many meters from its start, or up to half again as far, then looks for the host's frame from around there,
			/// stepping toward where the host is and back, as a player across the room who looks its way. player2.apart.txt holds when it
			/// arrived, on the clock of player2.outcomes.txt: a line for each search, as an overturned
			/// alignment starts another.
			/// </summary>
			public float joinerApartMeters;
			/// <summary>
			/// Above 0: the run ends this many seconds after Player 2's alignment is refined (tight and
			/// confirmed, so what it maps is shared), however much of <see cref="minutes"/> is left: enough
			/// to judge how soon and how well it aligned.
			/// </summary>
			public float secondsAfterRefined;
			/// <summary>Player 2 joins on two agreeing single-frame results: the other side of an A/B against the one-result, several-frame join.</summary>
			public bool plainJoin;
			/// <summary>Player 2 finds the host by session discovery (multicast) instead of dialing it directly.</summary>
			public bool joinerDiscovers;
			/// <summary>Player 2 sees through a phone's camera: a 4:3 frame <see cref="PhoneHorizontalFov"/> degrees wide, held below the eyes.</summary>
			public bool joinerPhone;
			/// <summary>
			/// Above 0: the joiners are this many of Multiplayer Play Mode's virtual players (2 at most), and no
			/// ParrelSync clone is opened. They run without Burst, so their head offsets read worse than a clone's.
			/// </summary>
			public int virtualPlayers;
			/// <summary>
			/// The main editor plays the operator, which has no headset: it only hosts. Needs <see cref="virtualPlayers"/>.
			/// The headset it names to stand in for it leads, and with two the other follows that one.
			/// </summary>
			public bool operatorHost;

			public RunSettings Copy() => (RunSettings)MemberwiseClone();
		}

		[Serializable]
		private class Run : RunSettings
		{
			public string folder;
			public double createdAt;
		}

		[Serializable]
		public struct Sample
		{
			public double time;
			public string phase;
			public Vector3 room;
			public Vector2 roomForward;
			public Vector3 head;
			// the drift itself: where the head really is, and the error between that and tracking
			// Player 2 only: how far its world has its own head from where the host's world has it, through the room both stand in
			public float alignmentError, alignmentYawError;
			public Vector3 trueHead;
			public Vector3 driftPosition;
			public float driftYaw;
			public float walked;
			public int sites, crossLinks, ownViews, otherViews, sharedViews, lockedViews;
			public int knots, edges, pairs, solves;
			public float lastSolveSeconds, lastSolveMoved;
			// raw tracking, the frame the graph measures in: the head and the room in it, and the rig's place for it and the graph's
			public Vector3 rawHead, rawRoom;
			public float rawRoomYaw;
			public Vector3 rigPosition;
			public float rigYaw;
			public Vector3 tipPosition;
			public float tipYaw;
			public bool hasTip;
			public int frame;
			public string mapping, graph;
			// what the sim walker moving this player says it is doing
			public string walker;
			public bool burst;
			public int workers;
		}

		private static Run run;
		private static string logPath;
		private static bool configured;
		private static double nextSample, nextWalk, nextGraphDump;
		private static float endsAt;
		private static ViewRecorder recorder;
		// kept through script reloads, which can come while Player 2 opens
		private const string WaitingKey = "Anaglyph.TwoPlayerTest.WaitingForPlayer", LaunchedAtKey = "Anaglyph.TwoPlayerTest.LaunchedAt", CloneOpenedKey = "Anaglyph.TwoPlayerTest.CloneOpened";
		private static bool WaitingForPlayer
		{
			get => SessionState.GetBool(WaitingKey, false);
			set => SessionState.SetBool(WaitingKey, value);
		}

		private static double nextCloneCheck;
		private static float recenterDue;
		private const string ClonePlayedKey = "Anaglyph.TwoPlayerTest.ClonePlayed";
		private static string refreshedFor;
		private static SimWalker followWalker;
		private static Vector3 followedPlace;

		static TwoPlayerTest()
		{
			// CloneSaveBlock does this job without ParrelSync's dialog, which hangs a clone nobody is watching
			if (ClonesManager.IsClone()) EditorPrefs.SetBool("ParrelSync_DisableClonesAssetSaving", false);
			EditorApplication.playModeStateChanged += OnPlayModeChanged;
			EditorApplication.update += Tick;
			// a script reload can come between a run ending and the editor being put back
			if (SimPlayer.IsMainEditor && !IsRunning && SessionState.GetString(ProfileBeforeKey, "").Length > 0) EditorApplication.update += RestoreEditorOnceIdle;
		}

		// ---- driving it --------------------------------------------------------

		[MenuItem(Menu + "Run for 5 Minutes")]
		private static void RunMenu() => Report(Launch(5f));

		[MenuItem(Menu + "Run for 5 Minutes Without the Graph")]
		private static void RunWithoutGraphMenu() => Report(Launch(5f, false));

		[MenuItem(Menu + "Run for 5 Minutes With a Virtual Player")]
		private static void RunWithVirtualPlayerMenu() => Report(Launch(new RunSettings { minutes = 5, virtualPlayers = 1 }));

		[MenuItem(Menu + "Run for 5 Minutes With an Operator Host")]
		private static void RunWithOperatorHostMenu() => Report(Launch(new RunSettings { minutes = 5, virtualPlayers = 2, operatorHost = true }));

		[MenuItem(Menu + "Stop")]
		private static void StopMenu()
		{
			EndQueue("stopped");
			if (Application.isPlaying) EditorApplication.isPlaying = false;
			else Finish();
		}

		[MenuItem(Menu + "Stop", true)]
		private static bool CanStop() => IsRunning || IsQueueActive;

		private static void Report(string problem)
		{
			if (problem != null) Debug.LogWarning($"[{nameof(TwoPlayerTest)}] {problem}");
		}

		private static bool IsRunning => SessionState.GetBool(RunningKey, false);

		/// <summary>
		/// Runs two players for <paramref name="minutes"/>, from edit mode in the main editor: the clone
		/// opened, play mode in and out, the clone closed. Read <see cref="LastSummary"/> afterwards.
		/// Returns why not, or null when it started.
		/// </summary>
		/// <param name="graph">Off for a baseline: no pairs matched, nothing solved.</param>
		/// <param name="speed">Meters a second both players keep up, 0 for a sprint of 3. The headset captures walked 1 to 1.3 on average.</param>
		/// <param name="seed">Non-zero: the drift, the start poses and the walkers follow it, so runs compare.</param>
		/// <param name="map">What becomes of the saved map, each of them the space's only copy: <see cref="MapNone"/> neither reads nor writes it, <see cref="MapBuild"/> starts empty and saves over it, <see cref="MapUse"/> starts from it and leaves it as it was, <see cref="MapGrow"/> starts from it and saves over it.</param>
		/// <param name="recenterAt">Above 0: seconds in, the host's tracking is recentered, and a minute later Player 2's, which each has to come back from.</param>
		/// <param name="misjoinDegrees">Not 0: Player 2's first alignment is turned by this much, which it has to notice and come back from.</param>
		/// <param name="misjoinUncheckedSeconds">Seconds that first alignment goes unchecked: past the watch's hold, what it shares has to be taken back from the host.</param>
		/// <param name="speedup">Above 0: both players cover their walk this many times faster, snapping between samples (<see cref="SimSpeedup"/>). The run still lasts <paramref name="minutes"/> of real time.</param>
		public static string Launch(float minutes, bool graph = true, int seed = 0, int stops = 6, float spacing = 6f, float speed = 0f, int map = MapNone, float recenterAt = 0, float misjoinDegrees = 0, float misjoinUncheckedSeconds = 0, bool record = false, float speedup = 0) =>
			Launch(new RunSettings { minutes = minutes, graph = graph, seed = seed, stops = stops, spacing = spacing, speed = speed, map = map, recenterAt = recenterAt, misjoinDegrees = misjoinDegrees, misjoinUncheckedSeconds = misjoinUncheckedSeconds, record = record, speedup = speedup });

		/// <summary>Runs two players as <paramref name="settings"/> say, in their environment when one is named.</summary>
		public static string Launch(RunSettings settings) => IsQueueActive ? "a queue is under way: stop it first" : Start(settings);

		private static string Start(RunSettings settings)
		{
			if (!SimPlayer.IsMainEditor) return "run this from the main editor, not a clone or a virtual player";
			if (Application.isPlaying) return "leave play mode first";
			if (EditorApplication.isCompiling) return "compiling";
			if (IsRunning) return "a run is already under way";
			if (settings.operatorHost && settings.virtualPlayers == 0) return "an operator host needs virtual players for its headsets";
			if (settings.virtualPlayers == 0 && ClonesManager.GetCloneProjectsPath().FirstOrDefault() == null)
				return "no ParrelSync clone of this project: make one in ParrelSync > Clones Manager, or run with virtual players";
			if (settings.virtualPlayers > 0)
			{
				string noVirtualPlayers = PrepareVirtualPlayers(settings);
				if (noVirtualPlayers != null) return noVirtualPlayers;
			}

			if (!string.IsNullOrEmpty(settings.environment))
			{
				if (!SimEnvironmentSetting.TryFind(settings.environment, out string environment, out string notFound)) return notFound;
				string notSet = SimEnvironmentSetting.Set(environment);
				if (notSet != null) return notSet;
			}

			ReimportSettings();
			run = JsonUtility.FromJson<Run>(JsonUtility.ToJson(settings));
			run.environment = SimEnvironmentSetting.Current;
			run.folder = Path.Combine(LogRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
			run.createdAt = Now;
			Directory.CreateDirectory(run.folder);
			File.WriteAllText(RunPath, JsonUtility.ToJson(run));
			File.Delete(LatestPath);

			// what the settings were goes back when the run ends
			SessionState.SetString(SettingsKey, $"{PlayModeAutoConnect.Setting.Value},{PlayModeDevice.Current},{PlayModeTrackingDrift.Setting.Value}");
			PlayModeAutoConnect.Setting.Value = true;
			PlayModeDevice.Current = settings.operatorHost ? SimulatedDevice.Operator : SimulatedDevice.HeadsetWithDepth;
			PlayModeTrackingDrift.Setting.Value = true;
			SessionState.SetBool(RunningKey, true);

			SessionState.EraseBool(CloneOpenedKey);
			string notOpened = settings.virtualPlayers > 0 ? null : OpenCloneIfClosed();
			if (notOpened != null)
			{
				Finish();
				return notOpened;
			}

			WaitingForPlayer = true;
			SessionState.SetFloat(LaunchedAtKey, (float)EditorApplication.timeSinceStartup);
			return null;
		}

		// once per run: a starting clone reads as closed until it writes its lockfile, and a clone still
		// closing from the last run reads as open, so this is asked again while waiting until it opens one
		private static string OpenCloneIfClosed()
		{
			if (SessionState.GetBool(CloneOpenedKey, false)) return null;
			string clone = ClonesManager.GetCloneProjectsPath().FirstOrDefault();
			try
			{
				if (clone != null && !ClonesManager.IsCloneProjectRunning(clone))
				{
					SessionState.SetBool(CloneOpenedKey, true);
					ClonesManager.OpenProject(clone);
				}
				return null;
			}
			catch (Exception e)
			{
				return $"can't open the clone: {e.Message}";
			}
		}

		/// <summary>The summary of the last run to finish, from either editor; empty while one is under way.</summary>
		public static string LastSummary => File.Exists(LatestPath) ? File.ReadAllText(LatestPath) : "";

		// ---- paths and clocks ------------------------------------------------------

		private static string LogRoot => Path.Combine(SimPlayer.ProjectRoot, "Logs", "TwoPlayerTest");
		// a build profile renames the product, and with it persistentDataPath: both players use the release catalog
		private static string SavedMapDirectory => Path.Combine(Path.GetDirectoryName(Application.persistentDataPath), SavedMapProduct, Maps.SpaceStore.CatalogFolder);
		private static string RunPath => Path.Combine(LogRoot, "run.json");
		private static string LatestPath => Path.Combine(LogRoot, "latest.txt");
		// the clone leaves this in the run's folder as it enters play
		private static string CloneReadyPath(Run forRun) => Path.Combine(forRun.folder, "clone-ready");
		// the host's head in room coordinates, which mean the same place to both players
		private static string HostPlacePath(Run forRun) => Path.Combine(forRun.folder, "host-place.json");
		private static string HostRoomPath(Run forRun) => Path.Combine(forRun.folder, "host-room.json");
		private static string HostGazePath(Run forRun) => Path.Combine(forRun.folder, "host-gaze.json");
		private static string MisalignmentsPath(Run forRun) => Path.Combine(forRun.folder, "player2.misaligned.txt");
		private static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

		private static Run ReadRun()
		{
			if (!File.Exists(RunPath)) return null;
			Run read = JsonUtility.FromJson<Run>(File.ReadAllText(RunPath));
			return read != null && Now < read.createdAt + read.minutes * 60 + RunGrace ? read : null;
		}

		// ---- entering and leaving play mode -----------------------------------------

		private static void OnPlayModeChanged(PlayModeStateChange change)
		{
			switch (change)
			{
				case PlayModeStateChange.ExitingEditMode:
					// before anything wakes: the two players must not walk or drift alike
					Run coming = ReadRun();
					ApplyMapMode(coming);
					if (coming != null && coming.seed != 0) SimLoopTest.SeedNextPlay(coming.seed + SimPlayer.Number - 1);
					break;

				case PlayModeStateChange.EnteredPlayMode:
					run = ReadRun();
					ApplyMapMode(run);
					configured = false;
					misaligned = offLastSample = false;
					misalignmentsTold = 0;
					sharedViewNoted = alignedNoted = searchNoted = refinedNoted = standing = capturing = false;
					nextSample = nextWalk = nextGraphDump = nextHostPlace = 0;
					nextFollowComplaint = 0;
					if (run == null) return;
					logPath = Path.Combine(run.folder, PlayerName + ".jsonl");
					leadNoted = false;
					endsAt = Time.realtimeSinceStartup + run.minutes * 60f;
					recenterDue = run.recenterAt > 0 ? Time.realtimeSinceStartup + run.recenterAt + (SimPlayer.IsMainEditor ? 0 : 60) : 0;
					break;

				case PlayModeStateChange.ExitingPlayMode:
					FinishRecording();
					logPath = null;
					break;

				case PlayModeStateChange.EnteredEditMode:
					ApplyMapMode(null);
					if (SimPlayer.IsMainEditor && IsRunning) Finish();
					break;
			}
		}

		private static void FinishRecording()
		{
			if (recorder == null) return;
			if (logPath != null)
			{
				if (VisualColocationConstraintProvider.Instance != null)
					File.WriteAllText(Path.ChangeExtension(logPath, ".graph.json"), VisualColocationConstraintProvider.Instance.Graph.ToDebugJson());
				recorder.Write(Path.ChangeExtension(logPath, ".views"));
			}

			recorder.Dispose();
			recorder = null;
		}

		// by default every run from an empty map: a saved one holds earlier runs' drift, and would
		// grow with this one's. Only the host's map is ever read or written
		private static void ApplyMapMode(Run coming)
		{
			int map = coming?.map ?? MapNone;
			bool host = SimPlayer.IsMainEditor;
			Maps.VisualMapPersistence.SkipLoadForTests = coming != null && !(host && (map == MapUse || map == MapGrow));
			Maps.VisualMapPersistence.SkipSaveForTests = coming != null && !(host && (map == MapBuild || map == MapGrow));
			Maps.SpaceStore.DirectoryForTests = coming != null ? SavedMapDirectory : null;
			SimEnvironmentRigFollower.JoinerStartOffset = coming != null ? Vector3.right * (MetersBesideHostAtStart * Mathf.Max(SimPlayer.Number - 1, 1)) : null;
		}

		// the host's summary, the settings as they were. The run gone is what closes Player 2
		private static void Finish()
		{
			WaitingForPlayer = false;
			SessionState.SetBool(RunningKey, false);
			Run ended = run ?? ReadRun();
			if (ended != null)
			{
				string summary = Summarize(ended);
				File.WriteAllText(Path.Combine(ended.folder, "summary.txt"), summary);
				File.WriteAllText(LatestPath, summary);
				Debug.Log($"[{nameof(TwoPlayerTest)}] {summary}");
				NoteQueuedRun(ended, summary);
			}

			if (File.Exists(RunPath)) File.Delete(RunPath);
			if (ended != null && ended.virtualPlayers > 0) LeaveVirtualPlayers();
			run = null;

			string[] settings = SessionState.GetString(SettingsKey, "").Split(',');
			if (settings.Length != 3) return;
			PlayModeAutoConnect.Setting.Value = bool.Parse(settings[0]);
			PlayModeDevice.Current = Enum.TryParse(settings[1], out SimulatedDevice device) ? device : SimulatedDevice.HeadsetWithDepth;
			PlayModeTrackingDrift.Setting.Value = bool.Parse(settings[2]);
		}

		private static void Tick()
		{
			if (ClonesManager.IsClone()) TickClone();
			else if (SimPlayer.IsMainEditor) TickQueue();

			if (WaitingForPlayer)
			{
				run ??= ReadRun();
				if (run != null && run.virtualPlayers > 0)
				{
					// the platform switch before this may still be importing
					if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
					WaitingForPlayer = false;
					StartVirtualPlayers(run);
					return;
				}

				if (EditorApplication.timeSinceStartup >= nextCloneCheck)
				{
					nextCloneCheck = EditorApplication.timeSinceStartup + 5;
					Report(OpenCloneIfClosed());
				}

				if (run != null && File.Exists(CloneReadyPath(run)))
				{
					WaitingForPlayer = false;
					string cloneEnvironment = File.ReadAllText(CloneReadyPath(run));
					if (cloneEnvironment != run.environment)
					{
						Report($"Player 2 opened {cloneEnvironment}, not {run.environment}: run abandoned");
						Finish();
						return;
					}

					EditorApplication.isPlaying = true;
				}
				else if (run == null || EditorApplication.timeSinceStartup - SessionState.GetFloat(LaunchedAtKey, 0) > LaunchTimeout)
				{
					Report("Player 2 never launched: is the clone stuck on a dialog, or is a stale Temp/UnityLockfile left in it?");
					Finish();
				}

				return;
			}

			if (!Application.isPlaying || logPath == null) return;

			if (!configured) configured = Configure();
			if (configured && !standing && Time.timeSinceLevelLoad >= SecondsBeforeStanding && StandOnNavMesh())
			{
				standing = true;
				captureFromTime = Time.realtimeSinceStartup + SecondsHeldAfterStanding;
			}

			// no view is mapped from where a player hung before it stood
			if (!capturing && VisualLocalizer.Instance != null)
			{
				capturing = standing && Time.realtimeSinceStartup >= captureFromTime;
				VisualLocalizer.Instance.HoldCapture = !capturing;
			}

			if (configured && run.operatorHost && !SimPlayer.IsMainEditor && !leadNoted && IsLead)
			{
				leadNoted = true;
				File.WriteAllText(LeadPath(run), PlayerName);
			}

			if (configured && !SimPlayer.IsMainEditor && !IsLead)
			{
				DescribeSolve();
				VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
				// from here it has the host's views to search: the clock its first alignment is timed on
				if (provider.Alignment.CurrentPhase == CanonAlignment.Phase.Searching && VisualLocalizer.Instance != null && VisualLocalizer.Instance.Map.Count > 0)
					NoteFirst(ref searchNoted, "search");
				if (HasFoundHost(provider)) NoteFirst(ref alignedNoted, "aligned");
				if (HasFoundHost(provider) && !provider.AlignmentUnconfirmed) NoteFirst(ref refinedNoted, "refined");
			}

			if (configured && IsLead && Time.realtimeSinceStartupAsDouble >= nextHostPlace) TellHostPlace();
			if (configured && run.record && recorder == null && VisualLocalizer.Instance != null)
				recorder = new ViewRecorder(VisualColocationConstraintProvider.Instance, VisualLocalizer.Instance, () => Now);

			double time = Time.realtimeSinceStartupAsDouble;
			if (recenterDue > 0 && Time.realtimeSinceStartup >= recenterDue)
			{
				recenterDue = 0;
				Debug.Log($"[{nameof(TwoPlayerTest)}] recentering");
				MainXRRig.SimulateRecenter();
			}

			if (time >= nextSample)
			{
				nextSample = time + 1;
				if (run.operatorHost && SimPlayer.IsMainEditor) WriteOperatorSample();
				else WriteSample();
				if (time >= nextGraphDump && VisualColocationConstraintProvider.Instance != null)
				{
					nextGraphDump = time + 20;
					recorder?.Refresh();
					KeyframeGraph graph = VisualColocationConstraintProvider.Instance.Graph;
					File.WriteAllText(Path.ChangeExtension(logPath, ".graph.json"), graph.ToDebugJson());
					File.AppendAllLines(Path.ChangeExtension(logPath, ".pairs.csv"), graph.PairLog);
					graph.PairLog.Clear();
					File.WriteAllLines(Path.ChangeExtension(logPath, ".outcomes.txt"), VisualColocationConstraintProvider.Instance.RecentOutcomes);
				}
			}

			// a tour ends, and the next one starts: nobody stops playing either
			if (time >= nextWalk)
			{
				nextWalk = time + 5 / Mathf.Max(run.speedup, 1);
				VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
				if (provider != null && VisualLocalizer.Instance != null && SimWalker.FindRoom() != null)
				{
					SimLoopTest.PlayerSpeed = run.speed;
					SimLoopTest.Speedup = run.speedup;
					if (!IsLead && !HasFoundHost(provider))
					{
						nextWalk = time + FollowCheckSeconds;
						if (run.joinerApartMeters > 0) SearchApart();
						else FollowHost();
					}
					else if (followWalker)
					{
						VisualLocalizer.Instance.HoldCapture = false;
						// the next tour needs a walker that isn't on its way out
						nextWalk = time + FollowCheckSeconds;
						UnityEngine.Object.Destroy(followWalker.gameObject);
						followWalker = null;
					}
					else if (!SimLoopTest.Current && (VisualLocalizer.Instance.Map.Count > 0 || !SimPlayer.IsMainEditor))
					{
						string noTour = SimLoopTest.Run(run.stops, run.spacing);
						if (noTour != null) Debug.LogWarning($"{nameof(TwoPlayerTest)}: no tour yet, {noTour}");
					}
				}
			}

			// the host hears of the refinement through Player 2's notes, and counts from when it does
			if (SimPlayer.IsMainEditor && run.secondsAfterRefined > 0 && !refinedNoted && File.Exists(FirstsPath(run, FollowerName(run))) && File.ReadAllText(FirstsPath(run, FollowerName(run))).Contains("refined "))
			{
				refinedNoted = true;
				endsAt = Mathf.Min(endsAt, Time.realtimeSinceStartup + run.secondsAfterRefined);
			}

			if (SimPlayer.IsMainEditor && Time.realtimeSinceStartup >= endsAt) EditorApplication.isPlaying = false;
		}

		// a joiner counts itself the authority, and so aligned, until the session comes up
		private static bool HasFoundHost(VisualColocationConstraintProvider provider) =>
			provider.Alignment.CurrentPhase == CanonAlignment.Phase.Aligned && !SyncBus.IsAuthority;

		private static void FollowHost()
		{
			// the tour's walker goes with it at the end of this frame
			if (SimLoopTest.Current)
			{
				SimLoopTest.StopCurrent();
				return;
			}

			if (!followWalker)
			{
				followWalker = AddPlayer2Walker("Following the Host");
				followedPlace = new Vector3(float.PositiveInfinity, 0, 0);
				SimWalker.SyncNavMesh();
			}

			string json = File.Exists(HostPlacePath(run)) ? File.ReadAllText(HostPlacePath(run)) : "";
			if (json.Length == 0) return;
			Vector3 hostPlace = JsonUtility.FromJson<Vector3>(json);

			// looking where the host looks, from wherever it stands near it
			string gaze = File.Exists(HostGazePath(run)) ? File.ReadAllText(HostGazePath(run)) : "";
			if (gaze.Length > 0) followWalker.Gaze = JsonUtility.FromJson<Vector2>(gaze);

			Transform room = SimWalker.FindRoom();
			Vector3 hostWorld = room.TransformPoint(hostPlace);
			if (followWalker.IsMoving && Vector3.Distance(hostWorld, room.TransformPoint(followedPlace)) < FollowSlack) return;
			followedPlace = hostPlace;
			Vector2 aside = UnityEngine.Random.insideUnitCircle * FollowRadius;
			// on the floor the host stands on, not one above or below it
			if (SimWalker.TryFindNavMeshBelow(hostWorld + new Vector3(aside.x, 0, aside.y), out Vector3 beside) && followWalker.GoTo(beside)) return;

			// the nav-mesh is where the room was when it was last placed: put it where the room is, and go to the host itself
			SimWalker.SyncNavMesh();
			if (SimWalker.TryFindNavMeshBelow(hostWorld, out Vector3 under) && followWalker.GoTo(under)) return;
			followedPlace = new Vector3(float.PositiveInfinity, 0, 0);
			if (Time.realtimeSinceStartup >= nextFollowComplaint)
			{
				nextFollowComplaint = Time.realtimeSinceStartup + 10;
				Debug.LogWarning($"[{nameof(TwoPlayerTest)}] Player 2 can't follow the host: {followWalker.Status}");
			}
		}

		private static float nextFollowComplaint;

		// where Player 2 searches from, in the room; none until it has picked one
		private static Vector3? apartPlace;
		private static bool walkingApart;

		private static void SearchApart()
		{
			if (SimLoopTest.Current)
			{
				SimLoopTest.StopCurrent();
				return;
			}

			if (!followWalker)
			{
				followWalker = AddPlayer2Walker("Searching Apart");
				apartPlace = null;
			}

			Transform room = SimWalker.FindRoom();
			VisualLocalizer localizer = VisualLocalizer.Instance;
			if (apartPlace is not Vector3 place)
			{
				// nothing seen from the start or on the way: the search starts where it arrives
				localizer.HoldCapture = walkingApart = true;
				if (followWalker.IsMoving || !TryApartSpot(out Vector3 spot) || !followWalker.GoTo(spot)) return;
				apartPlace = room.InverseTransformPoint(spot);
				return;
			}

			if (followWalker.IsMoving) return;

			if (walkingApart)
			{
				walkingApart = false;
				localizer.HoldCapture = false;
				File.AppendAllText(Path.ChangeExtension(logPath, ".apart.txt"), Time.realtimeSinceStartup.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "\n");
			}

			// a few steps toward where the host is and back, as someone across the room looks its way
			Vector3 searchSpot = room.TransformPoint(place);
			string json = File.Exists(HostPlacePath(run)) ? File.ReadAllText(HostPlacePath(run)) : "";
			Vector3 towardHost = json.Length > 0 ? room.TransformPoint(JsonUtility.FromJson<Vector3>(json)) - searchSpot : Vector3.zero;
			towardHost.y = 0;
			towardApproach = !towardApproach && towardHost.magnitude > 1f;
			Vector2 aside = UnityEngine.Random.insideUnitCircle * (towardApproach ? 0.7f : 0.3f);
			followWalker.GoTo(searchSpot + (towardApproach ? towardHost.normalized * UnityEngine.Random.Range(1.5f, FollowRadius) : Vector3.zero) + new Vector3(aside.x, 0, aside.y));
		}

		private static bool towardApproach;

		// across the room: on the start's floor and no more than half again as far as asked, not on another
		// floor, the ground outside or the far end of the building, where nothing the host sees shows
		private static bool TryApartSpot(out Vector3 spot)
		{
			Vector3 head = MainXRRig.Camera.transform.position;
			float floor = head.y - followWalker.eyeHeight;
			for (int attempt = 0; attempt < 64; attempt++)
			{
				if (!followWalker.RandomReachable(run.joinerApartMeters, out spot) || Mathf.Abs(spot.y - floor) > 0.5f) continue;
				if (new Vector2(spot.x - head.x, spot.z - head.z).magnitude <= 1.5f * run.joinerApartMeters) return true;
			}

			spot = default;
			return false;
		}

		// a prefab that never saved a setting holds the default from its last import, not the code's
		private static void ReimportSettings() => AssetDatabase.ImportAsset("Assets/Anaglyph/LaserTag/MapManager.prefab", ImportAssetOptions.ForceUpdate);

		private static SimWalker AddPlayer2Walker(string name)
		{
			SimWalker walker = SimLoopTest.AddWalker(new GameObject(name));
			if (run.joinerPhone) walker.eyeHeight -= PhoneBelowEyes;
			return walker;
		}

		// Player 2 plays each run once, and closes when no run follows
		private static void TickClone()
		{
			if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
			Run current = ReadRun();
			string played = SessionState.GetString(ClonePlayedKey, "");
			if (Application.isPlaying)
			{
				if (played.Length > 0 && current?.folder != played) EditorApplication.isPlaying = false;
				return;
			}

			if (current != null && current.folder != played)
			{
				// the clone shares Assets, which may have changed since it last looked, its environment with them. A reload here starts this over
				if (refreshedFor != current.folder)
				{
					refreshedFor = current.folder;
					ReimportSettings();
					AssetDatabase.Refresh();
					return;
				}

				SessionState.SetString(ClonePlayedKey, current.folder);
				PlayModeAutoConnect.Setting.Value = true;
				PlayModeAutoConnect.JoinByDiscovery = current.joinerDiscovers;
				PlayModeDevice.Current = SimulatedDevice.HeadsetWithDepth;
				PlayModeTrackingDrift.Setting.Value = true;
				File.WriteAllText(CloneReadyPath(current), SimEnvironmentSetting.Current);
				EditorApplication.isPlaying = true;
			}
			else if (current == null && played.Length > 0 && !QueueExpectsAnotherRun) EditorApplication.Exit(0);
		}

		private static bool Configure()
		{
			VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
			if (provider == null) return false;

			SerializedObject providerFields = new(provider);
			providerFields.FindProperty("graphSettings.enabled").boolValue = run.graph;
			if (run.plainJoin)
			{
				providerFields.FindProperty("joinOnOneResult").boolValue = false;
				providerFields.FindProperty("joinFrames").intValue = 1;
			}

			providerFields.ApplyModifiedPropertiesWithoutUndo();
			bool phone = run.joinerPhone && !SimPlayer.IsMainEditor;
			PassthroughCapture.CropRenderedFramesToAspectForTests = phone ? PhoneAspect : 0;
			// the rendered frame PhoneHorizontalFov wide, cropped to the phone's aspect by the capture
			if (phone) MainXRRig.Camera.fieldOfView = Camera.HorizontalToVerticalFieldOfView(PhoneHorizontalFov, MainXRRig.Camera.aspect);
			if (!SimPlayer.IsMainEditor)
			{
				provider.MisalignNextAlignmentForTests = run.misjoinDegrees;
				provider.HoldNextCheckForTests = run.misjoinUncheckedSeconds;
			}
			return true;
		}

		private static void WriteSample()
		{
			Transform room = SimWalker.FindRoom();
			VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
			VisualLocalizer localizer = VisualLocalizer.Instance;
			if (room == null || MainXRRig.Instance == null || provider == null || localizer == null) return;

			Vector3 forward = room.forward;
			Sample s = new()
			{
				time = Now,
				phase = provider.Alignment.CurrentPhase.ToString(),
				room = room.position,
				roomForward = new Vector2(forward.x, forward.z),
				head = MainXRRig.Camera.transform.position,
				frame = Time.frameCount,
				burst = Unity.Burst.BurstCompiler.IsEnabled,
				workers = Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount,
				mapping = localizer.Mapping.ToString(),
				walker = SimWalker.Instance ? $"{SimWalker.Instance.name}: {SimWalker.Instance.Status}{(SimWalker.Instance.IsMoving ? ", moving" : "")}" : "none",
				graph = provider.Graph.Summary,
				walked = provider.Track.Path,
				sites = provider.Sites.Count,
				knots = provider.Graph.KnotCount,
				edges = provider.Graph.EdgeCount,
				pairs = provider.Graph.PairsTried,
				solves = provider.Graph.Solves,
				lastSolveSeconds = provider.Graph.LastSolveSeconds,
				lastSolveMoved = provider.Graph.LastSolveMoved,
			};

			if (provider.Alignment.CurrentPhase == CanonAlignment.Phase.Aligned)
			{
				Pose canon = provider.Alignment.CanonSpacePose;
				Matrix4x4 worldFromRaw = MainXRRig.TrackingSpace.localToWorldMatrix * Matrix4x4.TRS(canon.position, canon.rotation, Vector3.one).inverse;
				Matrix4x4 rawFromWorld = worldFromRaw.inverse;
				s.rawHead = rawFromWorld.MultiplyPoint3x4(s.head);
				s.rawRoom = rawFromWorld.MultiplyPoint3x4(s.room);
				Vector3 forwardInRaw = rawFromWorld.MultiplyVector(forward);
				s.rawRoomYaw = Mathf.Atan2(forwardInRaw.x, forwardInRaw.z);
				s.rigPosition = worldFromRaw.GetPosition();
				Vector3 rigForward = worldFromRaw.MultiplyVector(Vector3.forward);
				s.rigYaw = Mathf.Atan2(rigForward.x, rigForward.z);
				s.hasTip = provider.Graph.TryTipTransform(out Unity.Mathematics.float4 tip);
				s.tipPosition = tip.xyz;
				s.tipYaw = tip.w;
			}

			Transform drift = SimTrackingDrift.Frame;
			if (drift)
			{
				s.trueHead = drift.InverseTransformPoint(s.head);
				s.driftPosition = drift.localPosition;
				s.driftYaw = drift.localRotation.eulerAngles.y;
			}

			foreach (VisualKeyframe k in localizer.Map.Keyframes)
			{
				if (provider.Track.IsOwn(k.node)) s.ownViews++;
				else s.otherViews++;
				if (k.shared) s.sharedViews++;
				if (k.locked) s.lockedViews++;
			}

			foreach (ConstraintSites.Site site in provider.Sites.Sites)
				if (site.crossLink)
					s.crossLinks++;

			if (IsLead)
			{
				File.WriteAllText(HostRoomPath(run), JsonUtility.ToJson(new Vector4(s.room.x, s.room.y, s.room.z, Yaw(s))));
				TellMisalignments();
			}
			else NoteMisalignment(ref s);

			File.AppendAllText(logPath, JsonUtility.ToJson(s) + "\n");
		}

		private static double nextHostPlace;
		private const double HostPlaceSeconds = 0.2;

		// where the host stands and which way it looks, in the room both players stand in: what Player 2 follows
		private static void TellHostPlace()
		{
			Transform room = SimWalker.FindRoom();
			if (room == null || MainXRRig.Instance == null) return;
			nextHostPlace = Time.realtimeSinceStartupAsDouble + HostPlaceSeconds;
			Transform head = MainXRRig.Camera.transform;
			Vector3 looking = (Quaternion.Inverse(room.rotation) * head.rotation).eulerAngles;
			File.WriteAllText(HostPlacePath(run), JsonUtility.ToJson(room.InverseTransformPoint(head.position)));
			File.WriteAllText(HostGazePath(run), JsonUtility.ToJson(new Vector2(looking.y, Mathf.DeltaAngle(0, looking.x))));
		}

		private static bool misaligned;
		private static SolveInputs solveDescribed;
		private static bool sharedViewNoted, alignedNoted, searchNoted, refinedNoted;
		private static bool standing, capturing;
		private static float captureFromTime;
		// the simulator's image trails the head by a few frames
		private const float SecondsHeldAfterStanding = 0.3f;
		// the room is put where this player's start has it on the first frames: not before
		private const float SecondsBeforeStanding = 1f;

		// each player starts on the floor below where its start spot left it, not in the air above it
		private static bool StandOnNavMesh()
		{
			if (SimWalker.FindRoom() == null) return false;
			SimWalker.SyncNavMesh();
			SimWalker walker = SimWalker.Instance;
			GameObject own = walker ? null : new GameObject("Standing on the Nav-mesh");
			if (own) walker = own.AddComponent<SimWalker>();
			bool stood = walker.StandOnNavMeshBelow(out Vector3 moved);
			if (stood) File.AppendAllText(Path.ChangeExtension(logPath, ".stood.txt"), $"moved {moved.x:F2} {moved.y:F2} {moved.z:F2} m onto the nav-mesh\n");
			if (own) UnityEngine.Object.Destroy(own);
			return stood;
		}
		// a frame whose matches the true pose explains this many of shows what the host saw: nothing before it could align
		private const int SharedViewMatches = 30;

		private static string FirstsPath(Run forRun, string player) => Path.Combine(forRun.folder, player + ".firsts.txt");
		private static bool leadNoted;

		private static void NoteFirst(ref bool noted, string what)
		{
			if (noted) return;
			noted = true;
			File.AppendAllText(FirstsPath(run, PlayerName), $"{what} {Time.realtimeSinceStartup.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}\n");
		}

		/// <summary>
		/// Each of Player 2's solves against the truth the room gives, in player2.solves.txt: the pose it
		/// found and the true one, each with how well it explains what was matched
		/// (<see cref="GravityPnP.Describe"/>). A true pose that explains the matches no better than a
		/// wrong one means the matches can't tell them apart; one that explains them better was missed.
		/// </summary>
		private static void DescribeSolve()
		{
			VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
			VisualLocalizer.KeepSolveInputs = true;
			VisualLocalizationResult result = provider != null ? provider.LastResult : default;
			SolveInputs inputs = result.inputs;
			Transform room = SimWalker.FindRoom();
			if (inputs == null || ReferenceEquals(inputs, solveDescribed) || room == null || MainXRRig.Instance == null) return;
			solveDescribed = inputs;
			string json = File.Exists(HostRoomPath(run)) ? File.ReadAllText(HostRoomPath(run)) : "";
			if (json.Length == 0 || inputs.correspondences.Count < 6) return;

			// the room stands still in tracking: where it was in the world the query was captured in
			Vector4 hostRoom = JsonUtility.FromJson<Vector4>(json);
			Transform space = MainXRRig.TrackingSpace;
			Matrix4x4 roomAtCapture = Matrix4x4.TRS(inputs.trackingSpace.position, inputs.trackingSpace.rotation, Vector3.one) *
			                          Matrix4x4.TRS(space.position, space.rotation, Vector3.one).inverse * Matrix4x4.TRS(room.position, room.rotation, Vector3.one);
			Matrix4x4 truth = Matrix4x4.TRS(hostRoom, Quaternion.Euler(0, hostRoom.w * Mathf.Rad2Deg, 0), Vector3.one) * roomAtCapture.inverse;
			Vector3 turned = truth.MultiplyVector(Vector3.forward);
			float trueYaw = Mathf.Atan2(turned.x, turned.z);
			Vector3 trueCenter = truth.MultiplyPoint3x4(inputs.cameras[0].position);

			StringBuilder text = new($"{Time.realtimeSinceStartup:F2} {provider.Alignment.CurrentPhase}, {inputs.cameras.Length} frames\n");
			if (result.pose.success)
			{
				text.Append($"   found {result.pose}: off by {Mathf.DeltaAngle(trueYaw * Mathf.Rad2Deg, result.pose.yaw * Mathf.Rad2Deg):F1}° and {Vector3.Distance(trueCenter, result.pose.cameraCenter):F2} m\n");
				text.Append($"      {GravityPnP.Describe(inputs.correspondences, inputs.intrinsics, inputs.cameras, inputs.settings, result.pose.yaw, result.pose.cameraCenter, out _)}\n");
			}
			else text.Append($"   no pose: {result.pose.failure}\n");

			text.Append($"   truth yaw={trueYaw * Mathf.Rad2Deg:F2}° center=({trueCenter.x:F3}, {trueCenter.y:F3}, {trueCenter.z:F3})\n");
			text.Append($"      {GravityPnP.Describe(inputs.correspondences, inputs.intrinsics, inputs.cameras, inputs.settings, trueYaw, trueCenter, out int explained)}\n");
			File.AppendAllText(Path.ChangeExtension(logPath, ".solves.txt"), text.ToString());
			if (explained >= SharedViewMatches) NoteFirst(ref sharedViewNoted, "shared");
		}

		// both players stand in one room: where the host's world has the room says where it has Player 2's head
		private static void NoteMisalignment(ref Sample s)
		{
			string json = File.Exists(HostRoomPath(run)) ? File.ReadAllText(HostRoomPath(run)) : "";
			if (json.Length == 0) return;
			Vector4 hostRoom = JsonUtility.FromJson<Vector4>(json);
			Vector3 inRoom = Quaternion.Euler(0, -Yaw(s) * Mathf.Rad2Deg, 0) * (s.head - s.room);
			Vector3 hostHas = (Vector3)hostRoom + Quaternion.Euler(0, hostRoom.w * Mathf.Rad2Deg, 0) * inRoom;
			s.alignmentError = Vector3.Distance(hostHas, s.head);
			s.alignmentYawError = Mathf.DeltaAngle(hostRoom.w * Mathf.Rad2Deg, Yaw(s) * Mathf.Rad2Deg);

			// a sample taken as an alignment is applied reads the new phase with the old pose: two in a row count
			bool off = IsMisaligned(s);
			bool now = off && (misaligned || offLastSample);
			offLastSample = off;
			if (now != misaligned)
			{
				string note = now
					? $"PLAYER 2 IS MISALIGNED: {s.alignmentError:F2} m and {s.alignmentYawError:F1}° from where the host's world has it"
					: s.phase == nameof(CanonAlignment.Phase.Aligned) ? $"Player 2 is aligned again: {s.alignmentError:F2} m, {s.alignmentYawError:F1}°" : $"Player 2 gave its alignment up ({s.phase})";
				Debug.LogWarning($"[{nameof(TwoPlayerTest)}] {note}");
				File.AppendAllText(MisalignmentsPath(run), $"{Time.realtimeSinceStartup:F2} {note}\n");
			}

			misaligned = now;
		}

		private static bool offLastSample;
		private static int misalignmentsTold;

		// the host's console says what Player 2 found, where whoever watches the run sees it
		private static void TellMisalignments()
		{
			if (!File.Exists(MisalignmentsPath(run))) return;
			string[] notes = File.ReadAllLines(MisalignmentsPath(run));
			for (; misalignmentsTold < notes.Length; misalignmentsTold++)
				Debug.LogWarning($"[{nameof(TwoPlayerTest)}] {notes[misalignmentsTold]} (Player 2's clock)");
		}

		// how long Player 2 took to align once it had a view of what the host saw: before that nothing could
		private static string FirstAlignment(Run ended, List<Sample> player)
		{
			float shared = -1, aligned = -1, search = -1, refined = -1;
			if (File.Exists(FirstsPath(ended, FollowerName(ended))))
				foreach (string line in File.ReadAllLines(FirstsPath(ended, FollowerName(ended))))
				{
					string[] parts = line.Split(' ');
					if (parts.Length != 2 || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float at)) continue;
					if (parts[0] == "shared") shared = at;
					if (parts[0] == "aligned") aligned = at;
					if (parts[0] == "search") search = at;
					if (parts[0] == "refined") refined = at;
				}

			if (aligned < 0) return shared < 0 ? "Player 2 never had a view of what the host saw; " : $"PLAYER 2 SAW WHAT THE HOST SAW at {shared:F0} s and never aligned; ";

			// how far apart the two worlds were as the headsets started, and as the first alignment left them
			int first = player.FindIndex(p => p.phase == nameof(CanonAlignment.Phase.Aligned) && p.otherViews > 0);
			int before = first > 0 ? player.FindLastIndex(first - 1, p => p.alignmentError > 0) : -1;
			string errors = first >= 0 && before >= 0
				? $", {player[first].alignmentError * 100:F0} cm and {Mathf.Abs(player[first].alignmentYawError):F1}° off against {player[before].alignmentError:F1} m and {Mathf.Abs(player[before].alignmentYawError):F0}° as the headsets started"
				: "";
			string sinceSearch = search >= 0 ? $"{Mathf.Max(0, aligned - search):F1} s after it had the host's views to search" : "";
			string sinceShared = shared >= 0 ? $"{Mathf.Max(0, aligned - shared):F1} s after its first view of what the host saw" : "";
			// samples come a second apart, so the one this many seconds after the first alignment is the refined one
			int settled = first >= 0 && refined >= 0 ? Mathf.Min(player.Count - 1, first + Mathf.RoundToInt(refined - aligned)) : -1;
			string refinement = settled >= 0 ? $", refined {Mathf.Max(0, refined - aligned):F0} s later to {player[settled].alignmentError * 100:F0} cm and {Mathf.Abs(player[settled].alignmentYawError):F1}°" : "";
			return $"Player 2 first aligned {sinceSearch}{(sinceSearch.Length > 0 && sinceShared.Length > 0 ? ", " : "")}{sinceShared}{errors}{refinement}; ";
		}

		// aligned, and not just because it hasn't begun to look
		private static bool IsMisaligned(in Sample player) =>
			player.phase == nameof(CanonAlignment.Phase.Aligned) && player.otherViews > 0 &&
			(player.alignmentError > MisalignedMeters || Mathf.Abs(player.alignmentYawError) > MisalignedDegrees);

		// ---- the summary ---------------------------------------------------------

		public static List<Sample> ReadSamples(string path)
		{
			List<Sample> samples = new();
			if (!File.Exists(path)) return samples;
			foreach (string line in File.ReadLines(path))
				if (line.Length > 0)
					samples.Add(JsonUtility.FromJson<Sample>(line));
			return samples;
		}

		private static float Yaw(in Sample s) => Mathf.Atan2(s.roomForward.x, s.roomForward.y);

		// where the viewer's world really has the other player's head: through its own room
		private static float HeadOffset(in Sample other, in Sample viewer)
		{
			float otherYaw = Yaw(other), viewerYaw = Yaw(viewer);
			float dx = other.head.x - other.room.x, dz = other.head.z - other.room.z;
			float height = other.head.y - other.room.y + viewer.room.y - other.head.y;
			float c = Mathf.Cos(-otherYaw), s = Mathf.Sin(-otherYaw);
			float roomX = c * dx + s * dz, roomZ = -s * dx + c * dz;
			c = Mathf.Cos(viewerYaw);
			s = Mathf.Sin(viewerYaw);
			float trueX = viewer.room.x + c * roomX + s * roomZ, trueZ = viewer.room.z - s * roomX + c * roomZ;
			return Mathf.Sqrt((trueX - other.head.x) * (trueX - other.head.x) + height * height + (trueZ - other.head.z) * (trueZ - other.head.z));
		}

		private static float Rms(IEnumerable<float> values)
		{
			float sum = 0;
			int count = 0;
			foreach (float v in values)
			{
				sum += v * v;
				count++;
			}

			return count > 0 ? Mathf.Sqrt(sum / count) : 0;
		}

		// how far the host's simulated tracking actually drifted, by walk apart, to hold against the headset's
		private static string DriftSummary(List<Sample> samples)
		{
			(float lo, float hi)[] ranges = { (3f, 10f), (10f, 30f), (30f, 60f), (60f, 120f), (120f, 250f), (250f, 600f) };
			float[] floorSum = new float[ranges.Length], yawSum = new float[ranges.Length];
			int[] counts = new int[ranges.Length];
			for (int i = 0; i < samples.Count; i++)
			{
				Sample a = samples[i];
				Quaternion turnA = Quaternion.Euler(0, a.driftYaw, 0);
				for (int j = i + 1; j < samples.Count; j++)
				{
					Sample b = samples[j];
					float walked = b.walked - a.walked;
					int range = Array.FindIndex(ranges, r => walked >= r.lo && walked < r.hi);
					if (range < 0) continue;
					// the same true place, through the tracking of each moment
					Vector3 difference = b.driftPosition + Quaternion.Euler(0, b.driftYaw, 0) * a.trueHead - (a.driftPosition + turnA * a.trueHead);
					floorSum[range] += difference.x * difference.x + difference.z * difference.z;
					float yaw = Mathf.DeltaAngle(a.driftYaw, b.driftYaw);
					yawSum[range] += yaw * yaw;
					counts[range]++;
				}
			}

			return "host's drift by walk apart: " + string.Join(", ", ranges.Select((r, i) =>
				counts[i] == 0 ? $"{r.lo:F0}-{r.hi:F0} m none" : $"{r.lo:F0}-{r.hi:F0} m {Mathf.Sqrt(floorSum[i] / counts[i]) * 100:F0} cm {Mathf.Sqrt(yawSum[i] / counts[i]):F2}°"));
		}

		private static string Summarize(Run ended)
		{
			List<Sample> host = ReadSamples(Path.Combine(ended.folder, LeadName(ended) + ".jsonl"));
			List<Sample> player = ReadSamples(Path.Combine(ended.folder, FollowerName(ended) + ".jsonl"));
			StringBuilder text = new($"two players, {ended.minutes:F1} min, graph {(ended.graph ? "on" : "off")}{(ended.seed != 0 ? $", seed {ended.seed}" : "")}{(ended.speed > 0 ? $", {ended.speed:F1} m/s" : "")}{(ended.map == MapUse ? ", from a saved map" : ended.map == MapGrow ? ", growing the saved map" : "")}{(ended.joinerPhone ? ", Player 2 on a phone" : "")}{(ended.virtualPlayers > 0 ? $", {ended.virtualPlayers} virtual player{(ended.virtualPlayers > 1 ? "s" : "")} without Burst" : "")}: ");
			if (ended.operatorHost)
			{
				text.Append($"{OperatorSummary(ended)}; {LeadName(ended)} stood in for it and is the host below, {FollowerName(ended)} is Player 2; ");
				if (host.Count > 0)
				{
					int aligned = host.FindIndex(s => s.phase == nameof(CanonAlignment.Phase.Aligned));
					text.Append(aligned < 0 ? "THE STAND-IN NEVER ALIGNED; " : $"the stand-in was aligned {host[aligned].time - host[0].time:F0} s into its run and ended {host[^1].phase} with {host[^1].ownViews} own views, {host[^1].sharedViews} shared; ");
				}
			}

			if (host.Count == 0 || player.Count == 0) return text.Append($"no comparison: {host.Count} host samples, {player.Count} from Player 2").ToString();

			List<(double time, float offset, float yaw, float apart)> pairs = new();
			int h = 0;
			foreach (Sample p in player)
			{
				// aligned, and not just because it hasn't begun to look
				if (p.phase != nameof(CanonAlignment.Phase.Aligned) || p.otherViews == 0) continue;
				while (h + 1 < host.Count && Math.Abs(host[h + 1].time - p.time) <= Math.Abs(host[h].time - p.time)) h++;
				Sample o = host[h];
				if (Math.Abs(o.time - p.time) > MaxSampleGap || o.phase != nameof(CanonAlignment.Phase.Aligned)) continue;
				float apart = new Vector2(p.head.x - o.head.x, p.head.z - o.head.z).magnitude;
				pairs.Add((p.time, HeadOffset(p, o), Mathf.DeltaAngle(Yaw(o) * Mathf.Rad2Deg, Yaw(p) * Mathf.Rad2Deg), apart));
				pairs.Add((p.time, HeadOffset(o, p), Mathf.DeltaAngle(Yaw(o) * Mathf.Rad2Deg, Yaw(p) * Mathf.Rad2Deg), apart));
			}

			if (pairs.Count == 0) return text.Append(FirstAlignment(ended, player)).Append("no moment with both players aligned").ToString();

			text.Append(FirstAlignment(ended, player));
			List<Sample> wrong = player.Where(p => IsMisaligned(p)).ToList();
			if (wrong.Count > 0)
			{
				Sample worst = wrong.OrderByDescending(p => p.alignmentError).First();
				int aligned = player.Count(p => p.phase == nameof(CanonAlignment.Phase.Aligned) && p.otherViews > 0);
				text.Append($"PLAYER 2 MISALIGNED for {wrong.Count} of {aligned} s aligned, from {wrong[0].time - player[0].time:F0} s to {wrong[^1].time - player[0].time:F0} s into its run (worst {worst.alignmentError:F1} m, {worst.alignmentYawError:F0}°); ");
			}

			int third = Mathf.Max(1, pairs.Count / 3);
			text.Append($"head offset within 20 m RMS {Rms(pairs.Where(x => x.apart < 20f).Select(x => x.offset)) * 100:F1} cm; ");
			text.Append("RMS ");
			text.Append(string.Join(" / ", Enumerable.Range(0, 3).Select(i => $"{Rms(pairs.Skip(i * third).Take(i < 2 ? third : int.MaxValue).Select(x => x.offset)) * 100:F0}")));
			text.Append($" cm by third of the run ({pairs.Count / 2} moments); ");
			(float lo, float hi)[] ranges = { (0f, 5f), (5f, 15f), (15f, float.PositiveInfinity) };
			text.Append("by distance apart: ");
			text.Append(string.Join(", ", ranges.Select(r =>
			{
				List<float> within = pairs.Where(x => x.apart >= r.lo && x.apart < r.hi).Select(x => x.offset).ToList();
				return $"{r.lo:F0}-{(float.IsInfinity(r.hi) ? "" : r.hi.ToString("F0"))} m {Rms(within) * 100:F0} cm";
			})));
			text.Append($"; yaw disagreement RMS {Rms(pairs.Select(x => x.yaw)):F2}°");

			if (host.All(s => s.room == host[0].room) && player.All(s => s.room == player[0].room))
				text.Append("; THE ROOM NEVER MOVED: is SimEnvironmentRigFollower enabled?");

			text.Append($"; {DriftSummary(host)}");

			Sample lastHost = host[^1], lastPlayer = player[^1];
			text.Append($"; host walked {lastHost.walked:F0} m, {lastHost.ownViews} own views + {lastHost.otherViews} others, {lastHost.sites} sites ({lastHost.crossLinks} cross-links), graph {lastHost.knots} knots, {lastHost.edges} edges from {lastHost.pairs} pairs, {lastHost.solves} solves (last {lastHost.lastSolveSeconds * 1000:F0} ms, moved {lastHost.lastSolveMoved * 100:F1} cm)");
			text.Append($"; Player 2 walked {lastPlayer.walked:F0} m, {lastPlayer.ownViews} own views + {lastPlayer.otherViews} others, {lastPlayer.sites} sites ({lastPlayer.crossLinks} cross-links), {lastPlayer.pairs} pairs tried, heard {lastPlayer.solves} solves");
			return text.ToString();
		}
	}

	/// <summary>A clone shares the main project's Assets and ProjectSettings, so it saves nothing into them.</summary>
	public class CloneSaveBlock : AssetModificationProcessor
	{
		public static string[] OnWillSaveAssets(string[] paths) => ClonesManager.IsClone() ? Array.Empty<string>() : paths;
	}
}
#endif
