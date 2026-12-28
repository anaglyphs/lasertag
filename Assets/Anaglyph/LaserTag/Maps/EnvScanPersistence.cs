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
		private bool capturing;
		// a restore in progress: the live map is still filling, and saving it now would cut the file short
		private string restoringSpace;
		// what was restored for a space: a live map with fewer chunks lost the restored one
		// to a clear, and must not overwrite the file it came from
		private string restoredSpace;
		private int restoredChunks;
		private int writeSequence;
		private int writtenSequence;
		private readonly object commitLock = new();

		public EnvScanPersistence(SpaceStore store) => this.store = store;

		public bool HasScan(Space space) => space != null && File.Exists(store.EnvScanPath(space.id));

		/// <summary>Captures the live map and saves it for the space. Skipped while a capture or a restore is under way.</summary>
		public async void Save(Space space)
		{
			EnvScanner scanner = EnvScanner.Instance;
			if (space == null || !scanner || capturing || restoringSpace != null) return;
			string spaceId = space.id, frameId = space.frameId;
			string path = store.EnvScanPath(spaceId);

			capturing = true;
			try
			{
				EnvScan scan = await EnvScan.CaptureAsync(scanner, space.name, encodesPerFrame: 2);
				if (scan == null || scan.ChunkCount == 0) return;
				if (spaceId == restoredSpace && scan.ChunkCount < restoredChunks)
				{
					Debug.Log($"[{nameof(EnvScanPersistence)}] the live map has {scan.ChunkCount} chunks, fewer than the {restoredChunks} restored: not saved over");
					return;
				}

				int sequence = ++writeSequence;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					string temp = $"{path}.{sequence}.tmp";
					Directory.CreateDirectory(Path.GetDirectoryName(path)!);
					using (FileStream f = new(temp, FileMode.Create, FileAccess.Write))
					using (BinaryWriter w = new(f))
					{
						w.Write(frameId ?? "");
						scan.Write(f);
					}
					if (Commit(temp, path, sequence))
						Debug.Log($"[{nameof(EnvScanPersistence)}] saved {scan.ChunkCount} chunks for space {spaceId} ({new FileInfo(path).Length / 1024} KB)");
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}
			}
			catch (Exception e) { Debug.LogException(e); }
			finally { capturing = false; }
		}

		private bool Commit(string temp, string path, int sequence)
		{
			lock (commitLock)
			{
				if (sequence < writtenSequence)
				{
					File.Delete(temp);
					return false;
				}
				SpaceStore.ReplaceFile(temp, path);
				writtenSequence = sequence;
				return true;
			}
		}

		/// <summary>
		/// Fuses the space's saved scan, if it is in the space's current frame, into the live
		/// map. Stops when <paramref name="token"/> is cancelled or the live map is cleared
		/// </summary>
		public async void Restore(Space space, CancellationToken token)
		{
			EnvScanner scanner = EnvScanner.Instance;
			if (!HasScan(space) || !scanner || restoringSpace != null) return;
			string spaceId = space.id, frameId = space.frameId;
			string path = store.EnvScanPath(spaceId);

			restoringSpace = spaceId;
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
				restoredSpace = spaceId;
				restoredChunks = uploaded;
				Debug.Log($"[{nameof(EnvScanPersistence)}] restored {uploaded} of {scan.ChunkCount} chunks for space {spaceId}");
			}
			catch (Exception e) { Debug.LogException(e); }
			finally { restoringSpace = null; }
		}
	}
}
