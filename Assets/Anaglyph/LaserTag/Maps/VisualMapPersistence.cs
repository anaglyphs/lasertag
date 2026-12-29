using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Anaglyph.XR.SharedSpaces;
using Anaglyph.XR.VisualLocalization;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.LaserTag.Maps
{
	/// <summary>
	/// A space's visual map on disk: <c>&lt;spaceId&gt;.vmap</c> beside its file, in the space's
	/// frame, and one vocabulary for the whole catalog (<c>vocabulary.vvoc</c>) that every
	/// map's place probes are made with. Saving snapshots the live map and the graph it hangs off
	/// on the main thread and writes on a worker; loading replaces both, free to go on moving, and
	/// has the rig relocalize against them, so the world frame comes back where the space left it
	/// and the map's objects land where they were. The caller decides whose map it is to save.
	/// </summary>
	public sealed class VisualMapPersistence
	{
		private const int VocabularySample = 30000;

		private readonly SpaceStore store;
		private VisualVocabulary vocabulary;
		private bool vocabularyLooked;
		private (int map, int graph) savedRevision = (-1, -1);
		private string savedSpace;
		private float lastSave = float.NegativeInfinity;
		private CancellationTokenSource autosave;
		private string autosaveSpace;

		// Only the main thread changes the active set. Workers and deletion lock the same space at commit.
		private sealed class PendingWrites
		{
			public string path;
			public int count;
			public volatile int minimumSequence;
		}

		private readonly Dictionary<string, PendingWrites> writesInFlight = new();
		private int writeSequence;
		private int recordedSequence;
		// what was loaded for the current space: a live map smaller than that is a fresh one
		// after a load that failed, and must not overwrite the file the loaded one came from
		private string loadedSpace;
		private int loadedKeyframes;
		// a space whose saved map has not relocalized the rig yet: the live map may be of
		// another room entirely, and saving it would replace the space's map with that room
		private string unverifiedSpace;
		// each keyframe's place probe once made: a keyframe never changes, so a synchronous
		// save (quitting, pausing) reuses them instead of quantizing the whole map again
		private readonly Dictionary<VisualKeyframe, ulong[]> probeCache = new();

		/// <summary>Seconds between unforced saves of a map that keeps growing.</summary>
		public float SaveInterval = 60f;
		/// <summary>Seconds a loaded map gets to relocalize the rig before it is dropped for a fresh one.</summary>
		public float RelocalizeTimeout = 30f;
		/// <summary>Likewise for a space the player didn't choose, one only guessed from the view: a wrong guess holds up the new room this long.</summary>
		public float GuessedRelocalizeTimeout = 12f;
		/// <summary>Seconds a space just shown waits for the rig to take an alignment before its map is loaded.</summary>
		public float AlignTimeout = 10f;

		// the fewest inliers a localization can be accepted on: a map with fewer landmarks can never relocalize anything
		private const int MinLandmarks = 30;

		public VisualMapPersistence(SpaceStore store)
		{
			this.store = store;
			store.VisualMapDeletionRequested += HandleVisualMapDeletionRequested;
		}

#if UNITY_EDITOR
		/// <summary>A test starting from no map: nothing saved is loaded.</summary>
		public static bool SkipLoadForTests;
		/// <summary>A test whose map is not to last: nothing it maps is saved over what was.</summary>
		public static bool SkipSaveForTests;
#endif

		private int mapsLoading;

		/// <summary>The space's saved map relocalized the rig: the live world is back in the space's frame.</summary>
		public event Action<Space> Relocalized = delegate { };

		public bool HasMap(Space space) => space != null && store.HasVisualMap(space.id);

		/// <summary>The catalog's vocabulary, read once; null until the first map saved builds it.</summary>
		public VisualVocabulary Vocabulary
		{
			get
			{
				if (vocabularyLooked) return vocabulary;
				vocabularyLooked = true;
				return vocabulary = ReadVocabulary();
			}
		}

		public async Awaitable<VisualVocabulary> LoadVocabularyAsync()
		{
			if (vocabularyLooked) return vocabulary;
			await Awaitable.BackgroundThreadAsync();
			VisualVocabulary loaded = ReadVocabulary();
			await Awaitable.MainThreadAsync();
			if (!vocabularyLooked) vocabulary = loaded;
			vocabularyLooked = true;
			return vocabulary;
		}

		private VisualVocabulary ReadVocabulary()
		{
			string path = store.VocabularyPath;
			if (!File.Exists(path)) return null;
			try
			{
				using FileStream f = new(path, FileMode.Open, FileAccess.Read);
				VisualVocabulary loaded = VisualVocabulary.Read(f);
				if (loaded == null) Debug.LogWarning($"[{nameof(VisualMapPersistence)}] {path} is not a vocabulary: ignored");
				return loaded;
			}
			catch (Exception e)
			{
				Debug.LogException(e);
				return null;
			}
		}

		/// <summary>A space's map header (its place probes), or null without one.</summary>
		public VisualMapHeader ReadHeader(string spaceId)
		{
			string path = store.VisualMapPath(spaceId);
			if (!File.Exists(path)) return null;
			try
			{
				using FileStream f = new(path, FileMode.Open, FileAccess.Read);
				return VisualMapFile.ReadHeader(f);
			}
			catch (Exception e)
			{
				Debug.LogException(e);
				return null;
			}
		}

		// ---- saving ------------------------------------------------------------

		/// <summary>
		/// Saves the live map under the space while the rig is aligned in the space's frame.
		/// Unforced saves are skipped while the map is unchanged, saved within
		/// <see cref="SaveInterval"/>, or still being written; a forced save always writes, and
		/// a synchronous one writes before returning (quitting, pausing), without building a
		/// vocabulary. Each write has its own temp file and sequence number, so an older write
		/// finishing after a newer one neither replaces the file nor rolls the record back.
		/// </summary>
		public void Save(Space space, bool force, bool synchronous, CancellationToken token = default)
		{
			if (force || synchronous) CancelAutosave();
			else if (autosave != null || writesInFlight.Count > 0 || token.IsCancellationRequested) return;
#if UNITY_EDITOR
			if (SkipSaveForTests) return;
#endif
			VisualLocalizer localizer = VisualLocalizer.Instance;
			VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
			if (space == null || localizer == null || provider == null) return;
			VisualMap map = localizer.Map;
			if (!CanSave(space, provider, map)) return;
			if (force || synchronous)
			{
				SaveSnapshot(space, map, provider.Graph.Revision, provider.SnapshotMap(), synchronous);
				return;
			}

			if (Time.realtimeSinceStartup - lastSave < SaveInterval) return;
			autosave = CancellationTokenSource.CreateLinkedTokenSource(token, provider.destroyCancellationToken, localizer.destroyCancellationToken);
			autosaveSpace = space.id;
			AutosaveAsync(space, provider, map, autosave).RunUntilCancelled();
		}

		private bool CanSave(Space space, VisualColocationConstraintProvider provider, VisualMap map) =>
			CanSaveScan(space) && (space.id != savedSpace || (map.Revision, provider.Graph.Revision) != savedRevision);

		/// <summary>The scan belongs to a verified frame, even if its visual map has not changed.</summary>
		public bool CanSaveScan(Space space)
		{
			VisualLocalizer localizer = VisualLocalizer.Instance;
			VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
			if (space == null || localizer == null || provider == null) return false;
			if (provider.SavedMapIsLoading || provider.HasPartialHostMap) return false;
			if (provider.Alignment.CurrentPhase != CanonAlignment.Phase.Aligned || provider.AlignmentUnconfirmed) return false;
			VisualMap map = localizer.Map;
			if (map.LandmarkCount < MinLandmarks || space.id == unverifiedSpace) return false;
			return space.id != loadedSpace || map.Count >= loadedKeyframes;
		}

		public void CancelAutosave()
		{
			CancellationTokenSource pending = autosave;
			autosave = null;
			autosaveSpace = null;
			pending?.Cancel();
		}

		private void HandleVisualMapDeletionRequested(string id)
		{
			if (autosaveSpace == id) CancelAutosave();
			// A worker may still be building probes and have no temp file to delete yet.
			if (writesInFlight.TryGetValue(id, out PendingWrites writes))
				lock (writes) writes.minimumSequence = writeSequence + 1;
			if (savedSpace != id) return;
			savedSpace = null;
			probeCache.Clear();
		}

		private async Awaitable AutosaveAsync(Space space, VisualColocationConstraintProvider provider, VisualMap map,
			CancellationTokenSource pending)
		{
			try
			{
				string frameId = space.frameId;
				VisualMapData data = await provider.SnapshotMapAsync(pending.Token);
				if (data == null || pending.IsCancellationRequested || frameId != space.frameId) return;
				if (CanSave(space, provider, map)) SaveSnapshot(space, map, provider.Graph.Revision, data, false);
			}
			finally
			{
				if (autosave == pending)
				{
					autosave = null;
					autosaveSpace = null;
				}
				pending.Dispose();
			}
		}

		private void SaveSnapshot(Space space, VisualMap map, int graphRevision, VisualMapData data, bool synchronous)
		{
			data.frameId = space.frameId;
			data.savedTicks = DateTime.UtcNow.Ticks;
			// the snapshot's keyframes in the map's order: their probes, where already made
			List<VisualKeyframe> sources = new(map.Keyframes);
			for (int i = 0; i < sources.Count && i < data.keyframes.Count; i++)
				if (probeCache.TryGetValue(sources[i], out ulong[] probe)) data.keyframes[i].probe = probe;
			(int map, int graph) revision = (map.Revision, graphRevision);
			int sequence = ++writeSequence;
			bool mayBuildVocabulary = writesInFlight.Count == 0;
			lastSave = Time.realtimeSinceStartup;
			if (!writesInFlight.TryGetValue(space.id, out PendingWrites writes))
			{
				writes = new PendingWrites { path = store.VisualMapPath(space.id) };
				writesInFlight.Add(space.id, writes);
			}
			writes.count++;
			if (synchronous)
			{
				try
				{
					WriteMap(data, writes, sequence, Vocabulary, false, out bool landed);
					Record(landed, sequence, sources, data, revision, space.id);
				}
				catch (Exception e) { Debug.LogException(e); }
				finally { FinishWrite(space.id); }
			}
			else WriteAsync(data, writes, sequence, revision, space.id, sources, mayBuildVocabulary).RunUntilCancelled();
		}

		private async Awaitable WriteAsync(VisualMapData data, PendingWrites writes, int sequence, (int map, int graph) revision, string spaceId,
			List<VisualKeyframe> sources, bool mayBuildVocabulary)
		{
			try
			{
				VisualVocabulary v = Vocabulary;
				bool hadVocabulary = v != null;
				bool landed;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					v = WriteMap(data, writes, sequence, v, mayBuildVocabulary, out landed);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}
				if (v != null) vocabulary = v;
				if (landed) Record(true, sequence, sources, data, revision, spaceId);
				// a vocabulary was built for a file that lost the race: the newer file has no probes yet
				else if (!hadVocabulary && v != null) savedRevision = (-1, -1);
			}
			catch (Exception e) { Debug.LogException(e); }
			finally { FinishWrite(spaceId); }
		}

		private void FinishWrite(string spaceId)
		{
			if (--writesInFlight[spaceId].count == 0) writesInFlight.Remove(spaceId);
		}

		// the record follows the newest write that is the file; an older one landing later leaves it
		private void Record(bool landed, int sequence, List<VisualKeyframe> sources, VisualMapData data, (int map, int graph) revision, string spaceId)
		{
			if (!landed || sequence < recordedSequence) return;
			if (sequence < writesInFlight[spaceId].minimumSequence) return;
			recordedSequence = sequence;
			Remember(sources, data);
			savedRevision = revision;
			savedSpace = spaceId;
		}

		private void Remember(List<VisualKeyframe> sources, VisualMapData data)
		{
			probeCache.Clear();
			for (int i = 0; i < sources.Count && i < data.keyframes.Count; i++)
				if (data.keyframes[i].probe != null) probeCache[sources[i]] = data.keyframes[i].probe;
		}

		// any thread: builds the vocabulary first if there is none and it may, probes the
		// keyframes with it, and writes the file through its own temp name
		private VisualVocabulary WriteMap(VisualMapData data, PendingWrites writes, int sequence, VisualVocabulary v, bool mayBuildVocabulary, out bool landed)
		{
			landed = false;
			if (sequence < writes.minimumSequence) return v;
			Directory.CreateDirectory(store.Directory);
			if (v == null && mayBuildVocabulary)
			{
				v = BuildVocabulary(data);
				if (v != null)
				{
					string vocabularyPath = store.VocabularyPath;
					using (FileStream f = new(vocabularyPath + ".tmp", FileMode.Create, FileAccess.Write)) v.Write(f);
					SpaceStore.ReplaceFile(vocabularyPath + ".tmp", vocabularyPath);
					Debug.Log($"[{nameof(VisualMapPersistence)}] built the catalog's vocabulary from {data.keyframes.Count} keyframes");
				}
			}

			if (v != null)
			{
				data.vocabulary = v.Id;
				foreach (VisualMapData.Keyframe k in data.keyframes)
					if (k.probe == null) k.probe = v.Bitset(k.descriptors, k.count, k.rows);
			}
			else foreach (VisualMapData.Keyframe k in data.keyframes) k.probe = null;

			string temp = $"{writes.path}.{sequence}.tmp";
			FileStream file;
			lock (writes)
			{
				if (sequence < writes.minimumSequence) return v;
				file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.Delete);
			}
			long size;
			using (file)
			{
				VisualMapFile.Write(data, file);
				size = file.Length;
			}
			landed = Commit(temp, writes, sequence);
			if (landed)
				Debug.Log($"[{nameof(VisualMapPersistence)}] saved {data.keyframes.Count} keyframes, {data.landmarks.Count} landmarks ({size / 1024} KB){(v == null ? ", no vocabulary yet: no place probes" : "")}");
			return v;
		}

		/// <summary>Makes the temp file the map unless a newer write already did; then the temp is discarded.</summary>
		private static bool Commit(string temp, PendingWrites writes, int sequence)
		{
			lock (writes)
			{
				if (sequence < writes.minimumSequence)
				{
					File.Delete(temp);
					return false;
				}
				SpaceStore.ReplaceFile(temp, writes.path);
				writes.minimumSequence = sequence;
				return true;
			}
		}

		// a sample of the map's descriptors, spread over its keyframes
		private static VisualVocabulary BuildVocabulary(VisualMapData data)
		{
			const int d = FeatureSet.DescriptorSize;
			int total = 0;
			foreach (VisualMapData.Keyframe k in data.keyframes) total += k.count;
			if (total < VisualVocabulary.Words) return null;
			List<half[]> sample = new(math.min(total, VocabularySample));
			Unity.Mathematics.Random random = new(7);
			float keep = math.min(1f, (float)VocabularySample / total);
			foreach (VisualMapData.Keyframe k in data.keyframes)
				for (int i = 0; i < k.count; i++)
				{
					if (random.NextFloat() > keep) continue;
					half[] row = new half[d];
					Array.Copy(k.descriptors, k.Row(i) * d, row, 0, d);
					sample.Add(row);
				}
			return VisualVocabulary.Build(sample);
		}

		// ---- loading -----------------------------------------------------------

		/// <summary>
		/// Loads the space's saved map, if it has one in the space's current frame, under the
		/// live localizer as one rigid piece, and has the rig relocalize against it. Gives up
		/// after <see cref="RelocalizeTimeout"/> (<see cref="GuessedRelocalizeTimeout"/> for a space
		/// <paramref name="isGuessed"/> says the player didn't choose), leaving a fresh map, and calls
		/// <paramref name="failed"/>: the headset is likely not in the space at all. Until the
		/// map relocalizes, the space's map file is not written. Cancelled when the space stops
		/// being the shown one.
		/// </summary>
		public async void LoadAndRelocalize(Space space, CancellationToken token, Action<Space> failed = null, Func<Space, bool> isGuessed = null)
		{
#if UNITY_EDITOR
			if (SkipLoadForTests) return;
#endif
			VisualLocalizer localizer = VisualLocalizer.Instance;
			VisualColocationConstraintProvider provider = VisualColocationConstraintProvider.Instance;
			bool guessed = space != null && isGuessed != null && isGuessed(space);
			unverifiedSpace = guessed || HasMap(space) ? space.id : null;
			if (unverifiedSpace == null) return;
			if (localizer == null || provider == null)
			{
				if (!guessed) return;
				await Awaitable.NextFrameAsync();
				if (!token.IsCancellationRequested) failed?.Invoke(space);
				return;
			}
			string path = store.VisualMapPath(space.id);

			void Unavailable()
			{
				if (token.IsCancellationRequested) return;
				if (guessed) failed?.Invoke(space);
				else Verified(space);
			}

			VisualMapData data;
			bool relocalizing;
			// Keep the initial frame private until the saved map takes over.
			mapsLoading++;
			provider.SavedMapIsLoading = true;
			try
			{
				try
				{
					await Awaitable.BackgroundThreadAsync();
					try
					{
						using FileStream f = new(path, FileMode.Open, FileAccess.Read);
						data = VisualMapFile.Read(f);
					}
					finally
					{
						await Awaitable.MainThreadAsync();
					}
				}
				catch (Exception e)
				{
					Debug.LogException(e);
					Unavailable();
					return;
				}

				if (token.IsCancellationRequested) return;
				if (!localizer || !provider)
				{
					if (guessed) Unavailable();
					return;
				}
				// Only an explicitly selected room can start a fresh map without evidence of its location.
				if (data == null)
				{
					Debug.LogWarning($"[{nameof(VisualMapPersistence)}] {path} is not a map: ignored");
					Unavailable();
					return;
				}
				if (data.frameId != space.frameId)
				{
					Debug.Log($"[{nameof(VisualMapPersistence)}] the saved map is in another frame than the space: ignored");
					Unavailable();
					return;
				}
				if (data.landmarks.Count < MinLandmarks)
				{
					Debug.Log($"[{nameof(VisualMapPersistence)}] the saved map has {data.landmarks.Count} landmarks, too few to relocalize against: ignored");
					Unavailable();
					return;
				}
				try
				{
					float alignDeadline = Time.realtimeSinceStartup + AlignTimeout;
					while (provider && provider.Alignment.CurrentPhase != CanonAlignment.Phase.Aligned && Time.realtimeSinceStartup < alignDeadline)
						await Awaitable.WaitForSecondsAsync(0.25f, token);
				}
				catch (OperationCanceledException) { return; }
				if (token.IsCancellationRequested) return;
				if (!localizer || !provider)
				{
					if (guessed) Unavailable();
					return;
				}
				if (provider.Alignment.CurrentPhase != CanonAlignment.Phase.Aligned)
				{
					Debug.Log($"[{nameof(VisualMapPersistence)}] the rig took no alignment in {AlignTimeout:F0} s ({provider.Alignment.CurrentPhase}): the saved map for space {space.id} is not loaded, and not replaced");
					provider.Note($"Map: {space.name} not loaded, the rig took no alignment in {AlignTimeout:F0} s");
					if (guessed) Unavailable();
					return;
				}

				// whatever was mapped since the space came up is in a frame about to be replaced
				bool restored;
				try { restored = provider.RestoreMap(data); }
				catch (Exception e)
				{
					Debug.LogException(e);
					provider.ClearMap();
					Unavailable();
					return;
				}
				if (!restored)
				{
					Debug.LogWarning($"[{nameof(VisualMapPersistence)}] {path} has no graph: ignored");
					Unavailable();
					return;
				}

				relocalizing = provider.RelocalizeAgainstMap(guessed);
			}
			finally
			{
				mapsLoading--;
				if (provider) provider.SavedMapIsLoading = mapsLoading > 0;
			}

			savedRevision = (localizer.Map.Revision, provider.Graph.Revision);
			savedSpace = space.id;
			loadedSpace = space.id;
			loadedKeyframes = localizer.Map.Count;
			probeCache.Clear();
			if (data.vocabulary != 0 && data.vocabulary == Vocabulary?.Id)
			{
				Dictionary<(uint owner, long timestamp), ulong[]> probes = new();
				foreach (VisualMapData.Keyframe k in data.keyframes)
					if (k.probe != null) probes[(k.owner, k.timestampNs)] = k.probe;
				foreach (VisualKeyframe k in localizer.Map.Keyframes)
					if (probes.TryGetValue((k.owner, k.timestampNs), out ulong[] probe)) probeCache[k] = probe;
			}
			Debug.Log($"[{nameof(VisualMapPersistence)}] loaded {localizer.Map.Count} keyframes for space {space.id}: {localizer.Quality}; relocalizing");
			provider.Note($"Map: loaded {space.name} ({space.id.Substring(0, 8)}), {localizer.Quality}");
			if (!relocalizing)
			{
				// a device with no rig is in the space's frame already, as the map is
				if (guessed) Unavailable();
				else if (!provider.IsAvailable) RelocalizedAgainst(space);
				else Debug.Log($"[{nameof(VisualMapPersistence)}] couldn't relocalize against the saved map for space {space.id}: it is not replaced");
				return;
			}

			// startup clears the scan and rebases the frame while the session comes up, and the
			// provider drops its map with them: put the loaded map back while it is still wanted
			int restores = 0;
			float timeout = guessed ? GuessedRelocalizeTimeout : RelocalizeTimeout;
			float deadline = Time.realtimeSinceStartup + timeout;
			bool placeUnfamiliar = false;
			void OnPlaceUnfamiliar() => placeUnfamiliar = true;
			provider.PlaceUnfamiliar += OnPlaceUnfamiliar;
			try
			{
				while (provider.KeepFrame || Time.realtimeSinceStartup < deadline)
				{
					await Awaitable.WaitForSecondsAsync(0.5f, token);
					if (token.IsCancellationRequested || !provider || !localizer) return;
					if (provider.Alignment.CurrentPhase != CanonAlignment.Phase.Relocalizing)
					{
						if (provider.Alignment.CurrentPhase == CanonAlignment.Phase.Aligned && !placeUnfamiliar) RelocalizedAgainst(space);
						return;
					}
					if (localizer.Map.Count >= loadedKeyframes / 2 || restores >= 3) continue;
					restores++;
					provider.RestoreMap(data);
					savedRevision = (localizer.Map.Revision, provider.Graph.Revision);
					Debug.Log($"[{nameof(VisualMapPersistence)}] the loaded map was cleared while relocalizing: restored ({restores})");
				}
			}
			catch (OperationCanceledException) { return; }
			finally
			{
				if (provider) provider.PlaceUnfamiliar -= OnPlaceUnfamiliar;
			}

			if (token.IsCancellationRequested || !provider || provider.KeepFrame || provider.Alignment.CurrentPhase != CanonAlignment.Phase.Relocalizing) return;
			Debug.Log($"[{nameof(VisualMapPersistence)}] the saved map didn't relocalize in {timeout:F0} s: starting a fresh one ({provider.LastAttemptDescription})");
			provider.Note($"Map: {space.name} didn't relocalize in {timeout:F0} s");
			localizer.Map.Clear();
			provider.Alignment.AbandonRelocalization();
			failed?.Invoke(space);
		}

		private void Verified(Space space)
		{
			if (unverifiedSpace == space.id) unverifiedSpace = null;
		}

		private void RelocalizedAgainst(Space space)
		{
			Verified(space);
			Relocalized.Invoke(space);
		}

		/// <summary>Forgets what was saved: the next unforced save writes.</summary>
		public void Invalidate(bool changingFrame = false)
		{
			CancelAutosave();
			savedRevision = (-1, -1);
			// Writes for the old frame may still land on disk, but cannot retain its keyframes here.
			recordedSequence = writeSequence + 1;
			probeCache.Clear();
			if (!changingFrame) return;
			loadedSpace = null;
			unverifiedSpace = null;
			savedSpace = null;
			lastSave = float.NegativeInfinity;
		}
	}
}
