#if UNITY_EDITOR
using System.IO;
using Anaglyph.XR;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR.SharedSpaces;
using Anaglyph.XR.VisualLocalization;
using Unity.PlayMode.Editor;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Profile;
using UnityEngine;

namespace Anaglyph.LaserTag.Editor
{
	// The joiners as Multiplayer Play Mode's virtual players, and the main editor as the operator.
	//
	// A Play Mode Scenario starts the virtual players and takes them in and out of play mode with
	// the main editor. They lose every shader while the main editor's platform is a device's, so
	// a run moves the editor to this computer's platform and puts the build profile back after.
	//
	// With an operator host no joiner has a host's frame to find: the headset the operator names
	// to stand in for it (FrameStandIn) leads, touring as a host would, and the other follows it.
	public static partial class TwoPlayerTest
	{
		private const string ProfileBeforeKey = "Anaglyph.TwoPlayerTest.ProfileBefore";
		private const string NoProfile = "none";

		private static string ScenarioPath(int players) =>
			$"Assets/Anaglyph/LaserTag/Editor/TwoPlayerTestScenarios/{players} Virtual Player{(players > 1 ? "s" : "")}.asset";

		private static BuildTarget ThisComputersTarget => Application.platform switch
		{
			RuntimePlatform.WindowsEditor => BuildTarget.StandaloneWindows64,
			RuntimePlatform.LinuxEditor => BuildTarget.StandaloneLinux64,
			_ => BuildTarget.StandaloneOSX,
		};

		private static bool IsScenarioIdle => PlayModeScenarioManager.State == PlayModeScenarioState.Idle;

		/// <returns>Why the virtual players can't run, or null with the editor on this computer's platform.</returns>
		private static string PrepareVirtualPlayers(RunSettings settings)
		{
			if (settings.virtualPlayers < 1) return "at least one virtual player is needed";
			if (settings.virtualPlayers > 2) return "two virtual players at most";
			if (AssetDatabase.LoadAssetAtPath<PlayModeScenario>(ScenarioPath(settings.virtualPlayers)) == null) return $"no play mode scenario at {ScenarioPath(settings.virtualPlayers)}";
			if (PlayModeScenarioManager.State != PlayModeScenarioState.Idle) return "a play mode scenario is running: stop it first";
			BuildProfile profile = BuildProfile.GetActiveBuildProfile();
			if (profile == null && EditorUserBuildSettings.activeBuildTarget == ThisComputersTarget) return null;

			if (SessionState.GetString(ProfileBeforeKey, "").Length == 0)
				SessionState.SetString(ProfileBeforeKey, profile ? AssetDatabase.GetAssetPath(profile) : NoProfile);
			// a virtual player is launched with the active profile, whatever the platform is by then
			if (profile != null) BuildProfile.SetActiveBuildProfile(null);
			if (EditorUserBuildSettings.activeBuildTarget != ThisComputersTarget &&
			    !EditorUserBuildSettings.SwitchActiveBuildTarget(NamedBuildTarget.Standalone, ThisComputersTarget))
				return $"the editor's platform couldn't be switched to {ThisComputersTarget}, which virtual players need";
			return null;
		}

		private static void StartVirtualPlayers(Run starting)
		{
			PlayModeScenarioManager.ActiveScenario = AssetDatabase.LoadAssetAtPath<PlayModeScenario>(ScenarioPath(starting.virtualPlayers));
			PlayModeScenarioManager.Start();
		}

		// the scenario stopped, and the editor as it was before the run
		private static void LeaveVirtualPlayers()
		{
			if (PlayModeScenarioManager.State != PlayModeScenarioState.Idle) PlayModeScenarioManager.Stop();
			EditorApplication.update -= RestoreEditorOnceIdle;
			EditorApplication.update += RestoreEditorOnceIdle;
		}

		// the default scenario, so the next press of Play starts no virtual players, and the build
		// profile the run moved the editor off, unless a queued run needs it off again
		private static void RestoreEditorOnceIdle()
		{
			if (PlayModeScenarioManager.State != PlayModeScenarioState.Idle || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
			EditorApplication.update -= RestoreEditorOnceIdle;
			if (IsRunning || QueueExpectsAnotherRun) return;
			PlayModeScenarioManager.ActiveScenario = null;
			string before = SessionState.GetString(ProfileBeforeKey, "");
			SessionState.EraseString(ProfileBeforeKey);
			if (before.Length == 0 || before == NoProfile) return;
			BuildProfile profile = AssetDatabase.LoadAssetAtPath<BuildProfile>(before);
			if (profile != null) BuildProfile.SetActiveBuildProfile(profile);
		}

		// ---- who leads -----------------------------------------------------------

		private static string PlayerName => SimPlayer.IsMainEditor ? "host" : $"player{SimPlayer.Number}";

		/// <summary>The player the others stay near until they are aligned: the host, or the headset standing in for an operator.</summary>
		private static bool IsLead =>
			run.operatorHost
				? VisualColocationConstraintProvider.Instance != null && VisualColocationConstraintProvider.Instance.StandsInForAuthority
				: SimPlayer.IsMainEditor;

		private static string LeadPath(Run forRun) => Path.Combine(forRun.folder, "lead.txt");

		private static string LeadName(Run forRun) =>
			!forRun.operatorHost ? "host" : File.Exists(LeadPath(forRun)) ? File.ReadAllText(LeadPath(forRun)) : "player2";

		private static string FollowerName(Run forRun) =>
			!forRun.operatorHost ? "player2" : LeadName(forRun) == "player2" ? "player3" : "player2";

		// ---- the operator ---------------------------------------------------------

		[System.Serializable]
		public struct OperatorSample
		{
			public double time;
			public string phase;
			public int views, sharedViews, landmarks, knots, edges, solves, scanChunks, clients;
			public bool standInNamed;
			public ulong standIn;
		}

		private static string OperatorLogPath(Run forRun) => Path.Combine(forRun.folder, "operator.jsonl");

		// what an operator holds for the headsets: it has no head or room to sample
		private static void WriteOperatorSample()
		{
			VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
			VisualLocalizer localizer = VisualLocalizer.Instance;
			if (provider == null || localizer == null) return;
			OperatorSample s = new()
			{
				time = Now,
				phase = provider.Alignment.CurrentPhase.ToString(),
				views = localizer.Map.Count,
				knots = provider.Graph.KnotCount,
				edges = provider.Graph.EdgeCount,
				solves = provider.Graph.Solves,
				scanChunks = EnvMesher.Instance ? EnvMesher.Instance.ChunksList.Count : 0,
				clients = Unity.Netcode.NetworkManager.Singleton ? Unity.Netcode.NetworkManager.Singleton.ConnectedClientsIds.Count : 0,
				standInNamed = provider.StandIn.assigned,
				standIn = provider.StandIn.client,
			};
			foreach (VisualKeyframe k in localizer.Map.Keyframes)
				if (k.shared)
					s.sharedViews++;
			File.AppendAllText(OperatorLogPath(run), JsonUtility.ToJson(s) + "\n");
			File.WriteAllLines(Path.Combine(run.folder, "operator.outcomes.txt"), provider.RecentOutcomes);
		}

		private static string OperatorSummary(Run ended)
		{
			if (!File.Exists(OperatorLogPath(ended))) return "the operator logged nothing";
			string[] lines = File.ReadAllLines(OperatorLogPath(ended));
			if (lines.Length == 0) return "the operator logged nothing";
			OperatorSample first = JsonUtility.FromJson<OperatorSample>(lines[0]), last = JsonUtility.FromJson<OperatorSample>(lines[^1]);
			double named = -1, viewed = -1, scanned = -1;
			foreach (string line in lines)
			{
				OperatorSample s = JsonUtility.FromJson<OperatorSample>(line);
				if (named < 0 && s.standInNamed) named = s.time - first.time;
				if (viewed < 0 && s.views > 0) viewed = s.time - first.time;
				if (scanned < 0 && s.scanChunks > 0) scanned = s.time - first.time;
			}

			string At(double seconds) => seconds < 0 ? "never" : $"at {seconds:F0} s";
			return $"operator named a stand-in {At(named)}, held its first view {At(viewed)} and its first scan chunk {At(scanned)}; " +
			       $"ended with {last.clients} connected, {last.views} views, {last.knots} knots, {last.edges} edges, {last.solves} solves, {last.scanChunks} scan chunks";
		}
	}
}
#endif
