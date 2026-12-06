using System;
using System.IO;
using System.Text;
using Anaglyph.Netcode;
using Anaglyph.XR;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR.DepthKit.EnvScanning.Registration;
using Anaglyph.XR.VisualLocalization;
using Unity.Collections;
using UnityEngine;

namespace Anaglyph.XR.SharedSpaces
{
	/// <summary>
	/// Saves what alignment works from, for diagnosing and tuning it offline: the live
	/// environment map (an .envscan); the visual
	/// localizer's map and the frames behind it (visual/: images, poses,
	/// intrinsics, features, landmark tracks, what became of every recent query, and the
	/// settings they ran under, and the map with its descriptors, map.vmap, to match views
	/// across passes offline); the constraint sites drift is corrected from and the track's
	/// segments, which give each keyframe its path and correction (sites.json);
	/// and a text summary of the active provider's state. One folder per capture under
	/// <see cref="EnvScan.DefaultDirectory"/>/diagnosis — on a Quest that is
	/// /sdcard/Android/data/&lt;package&gt;/files/EnvScans/diagnosis
	/// </summary>
	public static class AlignmentDiagnosis
	{
		public static bool InProgress { get; private set; }

		/// <summary>Development builds: creating this file (e.g. with adb shell touch) captures a diagnosis.</summary>
		public static string CaptureRequestFile => Path.Combine(EnvScan.DefaultDirectory, "capture-diagnosis");

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
		private static async void WatchForCaptureRequests()
		{
			if (!Debug.isDebugBuild || Application.isEditor) return;
			while (Application.isPlaying)
			{
				await Awaitable.WaitForSecondsAsync(2);
				if (!File.Exists(CaptureRequestFile)) continue;
				File.Delete(CaptureRequestFile);
				try { await CaptureAsync(); }
				catch (Exception e) { Debug.LogException(e); }
			}
		}

		/// <summary>Captures everything available; returns the folder written, or throws.</summary>
		public static async Awaitable<string> CaptureAsync()
		{
			if (InProgress) throw new InvalidOperationException("a capture is already in progress");
			EnvScanner scanner = EnvScanner.Instance;
			if (scanner == null) throw new InvalidOperationException("no environment scanner");

			InProgress = true;
			try
			{
				string folder = Path.Combine(EnvScan.DefaultDirectory, "diagnosis", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
				Directory.CreateDirectory(folder);

				StringBuilder info = new();
				info.AppendLine($"captured {DateTime.Now:u}, build {NetcodeManagement.GameVersion}, device {SystemInfo.deviceModel}");
				AppendState(info, VisualColocationConstraintProvider.Instance);

				await Save(info, folder, "map", () => EnvScan.CaptureAsync(scanner, label: "live map"));

				await SaveVisual(info, folder);
				SaveSites(info, folder);

				File.WriteAllText(Path.Combine(folder, "info.txt"), info.ToString());
				Debug.Log($"[{nameof(AlignmentDiagnosis)}] saved to {folder}\n{info}");
				return folder;
			}
			finally
			{
				InProgress = false;
			}
		}

		// one file's failure is noted in the summary rather than losing the others
		private static async Awaitable Save(StringBuilder info, string folder, string name, Func<Awaitable<EnvScan>> capture)
		{
			try
			{
				EnvScan scan = await capture();
				if (scan == null)
				{
					info.AppendLine($"{name}: the scan was cleared while it was read");
					return;
				}
				scan.Save(Path.Combine(folder, name + EnvScan.Extension));
				info.AppendLine($"{name}: {scan}");
			}
			catch (Exception e)
			{
				info.AppendLine($"{name}: FAILED {e.Message}");
				Debug.LogException(e);
			}
		}

		private static async Awaitable SaveVisual(StringBuilder info, string folder)
		{
			VisualLocalizer localizer = VisualLocalizer.Instance;
			if (localizer == null)
			{
				info.AppendLine("visual: no localizer");
				return;
			}

			try
			{
				string visual = Path.Combine(folder, "visual");
				// the same instant as the export: the map goes on growing while it writes
				VisualMapData map = VisualMapFile.Snapshot(localizer.Map, pose => pose, Quaternion.identity);
				map.savedTicks = DateTime.UtcNow.Ticks;
				await localizer.ExportAsync(visual);
				info.AppendLine($"visual: {localizer.Quality}, {localizer.Frames.Count} frames logged{(localizer.IsAvailable ? "" : " (localizer unavailable: no camera or models)")}");
				await WriteMap(map, Path.Combine(visual, "map" + VisualMapFile.Extension));

				VisualColocationConstraintProvider colocation = VisualColocationConstraintProvider.Instance;
				if (colocation != null)
				{
					File.WriteAllLines(Path.Combine(visual, "outcomes.txt"), colocation.RecentOutcomes);
					File.WriteAllText(Path.Combine(visual, "colocation-settings.json"), JsonUtility.ToJson(colocation, true));
					info.AppendLine($"visual last outcome: {colocation.LastOutcome ?? "none"}");
				}
			}
			catch (Exception e)
			{
				info.AppendLine($"visual: FAILED {e.Message}");
				Debug.LogException(e);
			}
		}

		// tens of megabytes: off the main thread, and back on it however the write ends
		private static async Awaitable WriteMap(VisualMapData map, string path)
		{
			await Awaitable.BackgroundThreadAsync();
			try
			{
				using FileStream file = new(path, FileMode.Create, FileAccess.Write);
				VisualMapFile.Write(map, file);
			}
			finally
			{
				await Awaitable.MainThreadAsync();
			}
		}

		// the constraint sites (where drift was measured, the correction each needed, how
		// much each counts at the head now) and the correction the rig is following
		private static void SaveSites(StringBuilder info, string folder)
		{
			try
			{
				VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
				if (provider == null)
				{
					info.AppendLine("sites: no visual provider");
					return;
				}

				ConstraintSites sites = provider.Sites;
				TrackAnchoring track = provider.Track;
				Vector3 head = MainXRRig.Instance != null ? MainXRRig.Camera.transform.position : Vector3.zero;
				Json j = new();
				j.BeginObject();
				j.Field("correction", provider.Alignment.SiteCorrection.AsPose);
				j.Field("path", track.Path);
				j.Field("segment", track.Current);
				j.Field("head", head);
				j.Key("sites");
				j.BeginArray();
				foreach (ConstraintSites.Site site in sites.Sites)
				{
					j.BeginObject();
					j.Field("id", site.id);
					j.Field("position", (Vector3)sites.PositionOf(site));
					j.Field("anchor", site.anchor);
					j.Field("correction", site.Latest.correction.AsPose);
					j.Field("sigmaTranslation", site.Latest.sigmaTranslation);
					j.Field("sigmaYaw", site.Latest.sigmaYaw);
					j.Field("path", site.path);
					j.Field("time", site.time);
					j.Field("crossLink", site.crossLink);
					j.Field("measurements", site.measurements);
					// every measurement as it came (the first and the latest), unmerged
					j.Key("history");
					j.BeginArray();
					if (site.history != null)
						foreach (ConstraintSites.Measurement m in site.history)
						{
							j.BeginObject();
							j.Field("camera", (Vector3)m.camera);
							j.Field("focus", (Vector3)m.focus);
							j.Field("correction", m.correction.AsPose);
							j.Field("sigmaTranslation", m.sigmaTranslation);
							j.Field("sigmaYaw", m.sigmaYaw);
							j.Field("path", m.path);
							j.Field("time", m.time);
							j.Field("crossLink", m.crossLink);
							j.Field("anchor", m.anchor);
							j.EndObject();
						}

					j.EndArray();
					j.EndObject();
				}

				j.EndArray();
				// where this session first mapped each place, and the correction it was mapped with
				j.Key("mapped");
				j.BeginArray();
				foreach (ConstraintSites.Measurement m in provider.MappedPlaces)
				{
					j.BeginObject();
					j.Field("focus", (Vector3)m.focus);
					j.Field("correction", m.correction.AsPose);
					j.Field("path", m.path);
					j.Field("time", m.time);
					j.EndObject();
				}

				j.EndArray();
				// the track: with a keyframe's node, how far along it was made and the correction that placed it
				j.Key("segments");
				j.BeginArray();
				foreach ((ulong node, float path, int generation, Pose4 correction) in track.Segments)
				{
					j.BeginObject();
					j.Field("node", node);
					j.Field("path", path);
					j.Field("generation", generation);
					j.Field("correction", correction.AsPose);
					j.Field("world", track.WorldOf(node).AsPose);
					j.EndObject();
				}

				j.EndArray();
				j.EndObject();
				File.WriteAllText(Path.Combine(folder, "sites.json"), j.ToString());
				info.AppendLine($"constraint sites: {sites.Count}, correction {provider.Alignment.SiteCorrection}, walked {track.Path:F0} m");
				if (provider.Graph != null) info.AppendLine($"keyframe graph: {provider.Graph.Summary}");
			}
			catch (Exception e)
			{
				info.AppendLine($"pose graph: FAILED {e.Message}");
				Debug.LogException(e);
			}
		}


		private static void AppendState(StringBuilder info, VisualColocationConstraintProvider provider)
		{
			if (MainXRRig.Instance)
			{
				Transform space = MainXRRig.TrackingSpace;
				info.AppendLine($"tracking space {space.position} {space.rotation.eulerAngles}");
				if (MainXRRig.Camera) info.AppendLine($"head {MainXRRig.Camera.transform.position} {MainXRRig.Camera.transform.rotation.eulerAngles}");
			}

			if (Colocator.Instance != null)
				info.AppendLine($"colocation state {Colocator.Instance.AlignmentState}");

			if (provider == null)
			{
				info.AppendLine("provider: none matching against a map");
				return;
			}

			CanonAlignment alignment = provider.Alignment;
			info.AppendLine($"provider {provider.GetType().Name}, phase {alignment.CurrentPhase}, alignment generation {alignment.Generation}");
			info.AppendLine($"canon space pose {alignment.CanonSpacePose.position} {alignment.CanonSpacePose.rotation.eulerAngles}, site correction {alignment.SiteCorrection}");
			info.AppendLine($"last attempt {provider.LastAttemptDescription}");
		}
	}
}
