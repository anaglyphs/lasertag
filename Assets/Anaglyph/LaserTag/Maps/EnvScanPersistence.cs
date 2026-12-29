using System;
using System.IO;
using System.Threading;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;

namespace Anaglyph.LaserTag.Maps
{
	/// <summary>
	/// A space's environment scan on disk: <c>&lt;spaceId&gt;.envscan</c> beside its file, the
	/// space's frame id followed by the live map's TSDF in that frame. Saving reads the live
	/// map back and codes it over several frames, then writes on a worker; restoring fuses
	/// it into the live map, which re-meshes what it receives. The caller decides when the
	/// live map is in the space's frame: saved scans are only ever written or restored then.
	/// </summary>
	public sealed class EnvScanPersistence
	{
		private readonly SpaceStore store;
		private EnvScanner scanner;
		private CancellationTokenSource capture;
		private string captureSpace;
		private readonly object publication = new();
		private long revision, savedRevision;
		private float lastCheckpoint = float.NegativeInfinity;
		// a restore in progress: the live map is still filling, and saving it now would cut the file short
		private CancellationToken? restoring;
		// A new area can bring the count back up after a clear without recovering any old cover.
		private SpaceFrame savedFrame;
		private int[] savedChunks;

		public EnvScanPersistence(SpaceStore store)
		{
			this.store = store;
			store.EnvScanDeletionRequested += HandleDeletion;
		}

		public bool HasScan(Space space) => space != null && File.Exists(store.EnvScanPath(space.id));

		public void StartWatching()
		{
			scanner = EnvScanner.Instance;
			if (!scanner) return;
			scanner.Updated += HandleUpdated;
			scanner.ChunkUploaded += HandleChunkUploaded;
			scanner.Cleared += HandleCleared;
			if (scanner.ChunkTable != null) revision++;
		}

		public void StopWatching()
		{
			CancelAutosave();
			if (!scanner) return;
			scanner.Updated -= HandleUpdated;
			scanner.ChunkUploaded -= HandleChunkUploaded;
			scanner.Cleared -= HandleCleared;
		}

		private void HandleUpdated() => revision++;

		private void HandleChunkUploaded(int index)
		{
			if (restoring == null) revision++;
		}

		private void HandleCleared()
		{
			CancelAutosave();
			savedRevision = revision;
			lastCheckpoint = float.NegativeInfinity;
		}

		public void CancelAutosave()
		{
			lock (publication) capture?.Cancel();
		}

		private void HandleDeletion(string id)
		{
			if (captureSpace == id) CancelAutosave();
			if (Guid.TryParse(id, out Guid guid) && savedFrame.spaceId == guid)
			{
				savedFrame = default;
				savedChunks = null;
			}
		}

		public void Checkpoint(Space space, float interval, CancellationToken token)
		{
			if (!scanner || capture != null || restoring != null || revision == savedRevision ||
				token.IsCancellationRequested || Time.realtimeSinceStartup - lastCheckpoint < interval) return;
			if (savedFrame.IsSet && savedFrame == space.Frame && savedChunks == null) return;
			lastCheckpoint = Time.realtimeSinceStartup;
			captureSpace = space.id;
			capture = CancellationTokenSource.CreateLinkedTokenSource(token, scanner.destroyCancellationToken);
			Save(space, revision, capture.Token).RunUntilCancelled();
		}

		private async Awaitable Save(Space space, long capturedRevision, CancellationToken token)
		{
			SpaceFrame frame = space.Frame;
			string frameId = space.frameId;
			string path = store.EnvScanPath(space.id);
			try
			{
				EnvScan scan = await EnvScan.CaptureAsync(scanner, space.name, encodesPerFrame: 2, token: token);
				if (scan == null || scan.ChunkCount == 0 || frame != space.Frame || token.IsCancellationRequested) return;
				if (frame == savedFrame && savedChunks != null)
				{
					foreach (int index in savedChunks)
					{
						if (scan.ContainsChunk(index)) continue;
						Debug.LogWarning($"[{nameof(EnvScanPersistence)}] live scan is missing saved chunk {index}. Keeping the previous file.");
						return;
					}
				}

				await Awaitable.BackgroundThreadAsync();
				try
				{
					if (token.IsCancellationRequested) return;
					string temp = path + ".tmp";
					Directory.CreateDirectory(Path.GetDirectoryName(path)!);
					using (FileStream f = new(temp, FileMode.Create, FileAccess.Write, FileShare.Delete))
					using (BinaryWriter w = new(f))
					{
						w.Write(frameId ?? "");
						scan.Write(f);
					}
					lock (publication)
					{
						if (token.IsCancellationRequested) File.Delete(temp);
						else SpaceStore.ReplaceFile(temp, path);
					}
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}
				if (token.IsCancellationRequested) return;
				savedRevision = capturedRevision;
				savedFrame = frame;
				savedChunks = scan.CopyChunkIndices();
				lastCheckpoint = Time.realtimeSinceStartup;
			}
			finally
			{
				capture.Dispose();
				capture = null;
				captureSpace = null;
			}
		}

		public async Awaitable Restore(Space space, CancellationToken token)
		{
			EnvScanner scanner = this.scanner;
			if (token.IsCancellationRequested || !HasScan(space) || !scanner || restoring?.IsCancellationRequested == false) return;
			string spaceId = space.id, frameId = space.frameId;
			string path = store.EnvScanPath(spaceId);
			int dimension = scanner.VoxPerChunkDim;

			CancelAutosave();
			restoring = token;
			savedFrame = space.Frame;
			savedChunks = null;
			try
			{
				EnvScan scan;
				string savedFrameId;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					using FileStream f = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
					using BinaryReader r = new(f);
					savedFrameId = r.ReadString();
					scan = savedFrameId == frameId ? EnvScan.Read(f, path, dimension) : null;
				}
				catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or FormatException)
				{
					if (!token.IsCancellationRequested)
						Debug.LogWarning($"[{nameof(EnvScanPersistence)}] Could not read {path}. Keeping the saved scan. {e.Message}");
					return;
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}

				if (token.IsCancellationRequested || !scanner || savedFrame != space.Frame) return;
				if (scan == null)
				{
					savedFrame = default;
					Debug.Log($"[{nameof(EnvScanPersistence)}] the saved scan for space {spaceId} is in another frame than the space: ignored");
					return;
				}
				string why = scan.Incompatibility(scanner);
				if (why != null)
				{
					Debug.LogWarning($"[{nameof(EnvScanPersistence)}] the saved scan for space {spaceId} was made on another grid ({why}): ignored");
					return;
				}

				int uploaded = await scan.UploadIntoAsync(scanner, token);
				if (token.IsCancellationRequested || !scanner || savedFrame != space.Frame) return;
				if (uploaded != scan.ChunkCount)
				{
					Debug.LogWarning($"[{nameof(EnvScanPersistence)}] restored only {uploaded} of {scan.ChunkCount} chunks for space {spaceId}. Keeping the previous file.");
					return;
				}
				savedChunks = scan.CopyChunkIndices();
				Debug.Log($"[{nameof(EnvScanPersistence)}] restored {uploaded} of {scan.ChunkCount} chunks for space {spaceId}");
			}
			finally
			{
				if (restoring == token) restoring = default;
			}
		}
	}
}
