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
		private long revision, savedRevision;
		private float lastCheckpoint = float.NegativeInfinity;
		// a restore in progress: the live map is still filling, and saving it now would cut the file short
		private CancellationToken? restoring;
		// what was restored for a space: a live map with fewer chunks lost the restored one
		// to a clear, and must not overwrite the file it came from
		private SpaceFrame restoredFrame;
		private int restoredChunks;

		public EnvScanPersistence(SpaceStore store) => this.store = store;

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

		public void CancelAutosave() => capture?.Cancel();

		public void Checkpoint(Space space, float interval, CancellationToken token)
		{
			if (!scanner || capture != null || restoring != null || revision == savedRevision ||
				token.IsCancellationRequested || Time.realtimeSinceStartup - lastCheckpoint < interval) return;
			capture = CancellationTokenSource.CreateLinkedTokenSource(token, scanner.destroyCancellationToken);
			Save(space, revision, capture.Token).RunUntilCancelled();
		}

		private async Awaitable Save(Space space, long capturedRevision, CancellationToken token)
		{
			string spaceId = space.id, frameId = space.frameId;
			string path = store.EnvScanPath(spaceId);
			try
			{
				EnvScan scan = await EnvScan.CaptureAsync(scanner, space.name, encodesPerFrame: 2, token: token);
				if (scan == null || scan.ChunkCount == 0) return;
				if (space.Frame == restoredFrame && scan.ChunkCount < restoredChunks)
				{
					Debug.Log($"[{nameof(EnvScanPersistence)}] the live map has {scan.ChunkCount} chunks, fewer than the {restoredChunks} restored: not saved over");
					return;
				}

				await Awaitable.BackgroundThreadAsync();
				try
				{
					if (token.IsCancellationRequested) return;
					string temp = path + ".tmp";
					Directory.CreateDirectory(Path.GetDirectoryName(path)!);
					using (FileStream f = new(temp, FileMode.Create, FileAccess.Write))
					using (BinaryWriter w = new(f))
					{
						w.Write(frameId ?? "");
						scan.Write(f);
					}
					if (token.IsCancellationRequested) File.Delete(temp);
					else SpaceStore.ReplaceFile(temp, path);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}
				if (token.IsCancellationRequested) return;
				savedRevision = capturedRevision;
				lastCheckpoint = Time.realtimeSinceStartup;
			}
			finally
			{
				capture.Dispose();
				capture = null;
			}
		}

		public async Awaitable Restore(Space space, CancellationToken token)
		{
			EnvScanner scanner = this.scanner;
			if (!HasScan(space) || !scanner || restoring?.IsCancellationRequested == false) return;
			string spaceId = space.id, frameId = space.frameId;
			string path = store.EnvScanPath(spaceId);

			restoring = token;
			try
			{
				EnvScan scan;
				string savedFrameId;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					using FileStream f = new(path, FileMode.Open, FileAccess.Read);
					using BinaryReader r = new(f);
					savedFrameId = r.ReadString();
					scan = savedFrameId == frameId ? EnvScan.Read(f, path) : null;
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}

				if (token.IsCancellationRequested || !scanner) return;
				if (scan == null)
				{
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
				if (token.IsCancellationRequested || !scanner) return;
				restoredFrame = space.Frame;
				restoredChunks = scan.ChunkCount;
				Debug.Log($"[{nameof(EnvScanPersistence)}] restored {uploaded} of {scan.ChunkCount} chunks for space {spaceId}");
			}
			finally
			{
				if (restoring == token) restoring = default;
			}
		}
	}
}
