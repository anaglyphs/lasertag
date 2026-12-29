using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using Anaglyph.XR.DepthKit.EnvScanning.Encoding;
using Anaglyph.XR.DepthKit.EnvScanning.Registration;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.DepthKit.EnvScanning
{
	/// <summary>
	/// A TSDF scan on the CPU: every populated chunk of the live map, each coded by
	/// <see cref="TsdfChunkCodec"/>, plus the grid it was made on and where the rig was.
	/// Saved to and loaded from a file; fused back into the live map, which re-meshes the
	/// chunks it receives
	/// </summary>
	public sealed class EnvScan
	{
		private const uint Magic = 0x534E5645; // "EVNS"
		private const int GzippedRawVersion = 1;
		private const int Version = 2;
		public const string Extension = ".envscan";

		// chunks read back from the GPU, or decoded, at once
		private const int ChunksPerBatch = 16;

		public float VoxSize { get; private set; }
		public float DistanceTruncationBand { get; private set; }
		public int VoxPerChunkDim { get; private set; }
		public int3 ChunkTableDims { get; private set; }
		public float3 OriginOffset { get; private set; }

		public string Label { get; set; } = "";
		public DateTime SavedAtUtc { get; private set; }

		/// <summary>World pose of the tracking space when captured.</summary>
		public Pose TrackingSpace { get; set; } = Pose.identity;
		/// <summary>World pose of the head (camera) when captured.</summary>
		public Pose Head { get; set; } = Pose.identity;
		/// <summary>
		/// The scan was made in K · world. Identity for scans captured now; older files were
		/// captured while the colocator eased the rig, with the scanner integrating where it was
		/// going, and keep that correction
		/// </summary>
		public Matrix4x4 SensorCorrection { get; set; } = Matrix4x4.identity;

		/// <summary>Chunk index → the chunk's voxels as <see cref="TsdfChunkCodec"/> codes them.</summary>
		private readonly Dictionary<int, byte[]> chunks = new();

		public int ChunkCount => chunks.Count;

		public int[] CopyChunkIndices()
		{
			int[] indices = new int[chunks.Count];
			chunks.Keys.CopyTo(indices, 0);
			return indices;
		}

		public bool ContainsChunk(int index) => chunks.ContainsKey(index);

		/// <summary>Bytes of coded voxels, all chunks together.</summary>
		public long CodedBytes
		{
			get
			{
				long sum = 0;
				foreach (byte[] coded in chunks.Values) sum += coded.Length;
				return sum;
			}
		}

		/// <summary>
		/// Where the room's points land in this scan's world frame: the corrected tracking
		/// space, as a gravity-aligned transform
		/// </summary>
		public Pose4 ScanFrame =>
			Pose4.FromMatrix(SensorCorrection) * Pose4.FromPose(TrackingSpace.position, TrackingSpace.rotation);

		/// <summary>Min and max chunk coordinates, inclusive.</summary>
		public (int3 min, int3 max) ChunkBounds
		{
			get
			{
				int3 min = int.MaxValue, max = int.MinValue;
				foreach (int index in chunks.Keys)
				{
					int3 c = IndexToCoord(index);
					min = math.min(min, c);
					max = math.max(max, c);
				}

				return (min, max);
			}
		}

		private EnvScan() { }

		private int VoxelsPerChunk => VoxPerChunkDim * VoxPerChunkDim * VoxPerChunkDim;

		private int3 IndexToCoord(int index) =>
			new(index % ChunkTableDims.x, index / ChunkTableDims.x % ChunkTableDims.y, index / (ChunkTableDims.x * ChunkTableDims.y));

		/// <summary>Null when this scan was made on <paramref name="scanner"/>'s chunk grid, else why not.</summary>
		public string Incompatibility(EnvScanner scanner)
		{
			if (scanner.VoxPerChunkDim != VoxPerChunkDim) return $"voxPerChunkDim {VoxPerChunkDim} ≠ scanner {scanner.VoxPerChunkDim}";
			if (math.any(scanner.ChunkTableDims != ChunkTableDims)) return $"chunkTableDims {ChunkTableDims} ≠ scanner {scanner.ChunkTableDims}";
			if (math.abs(scanner.VoxSize - VoxSize) > 1e-6f) return $"voxSize {VoxSize} ≠ scanner {scanner.VoxSize}";
			if (math.abs(scanner.DistanceTruncationBand - DistanceTruncationBand) > 1e-6f) return $"truncation band {DistanceTruncationBand} ≠ scanner {scanner.DistanceTruncationBand}";
			if (math.any(math.abs(scanner.OriginOffset - OriginOffset) > 1e-6f)) return $"origin offset {OriginOffset} ≠ scanner {scanner.OriginOffset}";
			return null;
		}

		// ---- capture / upload --------------------------------------------------

		/// <summary>
		/// Reads every reserved chunk with at least one integrated voxel out of the live map
		/// and codes it, a batch at a time, the coding on worker threads. Poses come from the
		/// main rig when it exists. Null when the scanner was cleared meanwhile: what was read
		/// is in a frame that no longer exists
		/// </summary>
		public static async Awaitable<EnvScan> CaptureAsync(EnvScanner scanner, string label = "",
			int encodesPerFrame = ChunksPerBatch, CancellationToken token = default)
		{
			if (encodesPerFrame < 1) throw new ArgumentOutOfRangeException(nameof(encodesPerFrame));
			if (token.IsCancellationRequested) return null;
			scanner.EnsureGpuResources();

			EnvScan scan = NewFor(scanner);
			scan.Label = label ?? "";
			if (MainXRRig.Instance)
			{
				Transform space = MainXRRig.TrackingSpace;
				scan.TrackingSpace = new Pose(space.position, space.rotation);
				if (MainXRRig.Camera)
				{
					Transform head = MainXRRig.Camera.transform;
					scan.Head = new Pose(head.position, head.rotation);
				}
			}

			bool cleared = false;
			void OnCleared() => cleared = true;
			scanner.Cleared += OnCleared;

			EnvScanner.ChunkReadbackBuffer[] readbacks = new EnvScanner.ChunkReadbackBuffer[ChunksPerBatch];
			NativeList<byte>[] coded = new NativeList<byte>[ChunksPerBatch];
			Awaitable<bool>[] reads = new Awaitable<bool>[ChunksPerBatch];
			JobHandle coding = default;
			try
			{
				List<int> stored = await scanner.ReadbackStoredChunks();
				if (cleared || !scanner || token.IsCancellationRequested) return null;
				if (stored == null) throw new InvalidOperationException("chunk table readback failed");

				for (int i = 0; i < math.min(ChunksPerBatch, stored.Count); i++)
				{
					readbacks[i] = scanner.CreateChunkReadbackBuffer();
					coded[i] = new NativeList<byte>(4096, Allocator.Persistent);
				}

				for (int start = 0; start < stored.Count; start += ChunksPerBatch)
				{
					int n = math.min(ChunksPerBatch, stored.Count - start);
					// every readback dispatches before the first is awaited: one GPU round trip per batch
					for (int i = 0; i < n; i++) reads[i] = scanner.ReadbackChunkInto(stored[start + i], readbacks[i]);

					// Drain every dispatched read before releasing any of the batch's buffers.
					bool failed = false;
					for (int i = 0; i < n; i++)
						if (!await reads[i]) failed = true;
					if (cleared || !scanner || token.IsCancellationRequested) return null;
					if (failed) throw new InvalidOperationException("chunk readback failed");

					// The readback buffers belong to this capture until all encoders finish.
					int scheduled = 0;
					for (int i = 0; i < n; i++)
					{
						if (scheduled == encodesPerFrame)
						{
							do await Awaitable.NextFrameAsync();
							while (!coding.IsCompleted);
							coding.Complete();
							if (cleared || !scanner || token.IsCancellationRequested) return null;
							scheduled = 0;
						}

						JobHandle encode = TsdfChunkCodec.ScheduleEncode(readbacks[i].data, scan.VoxPerChunkDim, coded[i], omitEmpty: true);
						coding = JobHandle.CombineDependencies(coding, encode);
						scheduled++;
					}

					while (!coding.IsCompleted) await Awaitable.NextFrameAsync();
					coding.Complete();

					if (cleared || !scanner || token.IsCancellationRequested) return null;
					for (int i = 0; i < n; i++)
						if (coded[i].Length > 0) scan.chunks[stored[start + i]] = coded[i].AsArray().ToArray();
				}
			}
			finally
			{
				coding.Complete();
				scanner.Cleared -= OnCleared;
				for (int i = 0; i < ChunksPerBatch; i++)
				{
					readbacks[i]?.Dispose();
					if (coded[i].IsCreated) coded[i].Dispose();
				}
			}

			return scan;
		}

		/// <summary>
		/// Fuses every chunk into the live map a batch per frame, decoding on worker threads.
		/// Stops when cancelled or when the scanner is cleared, since the scan then belongs to
		/// a frame the live map left. Returns how many chunks went in
		/// </summary>
		public async Awaitable<int> UploadIntoAsync(EnvScanner scanner, CancellationToken token = default)
		{
			ThrowIfIncompatible(scanner);

			bool cleared = false;
			void OnCleared() => cleared = true;
			scanner.Cleared += OnCleared;

			int[] indices = CopyChunkIndices();
			NativeArray<EnvScanner.Voxel>[] voxels = new NativeArray<EnvScanner.Voxel>[ChunksPerBatch];
			NativeArray<byte>[] encoded = new NativeArray<byte>[ChunksPerBatch];
			NativeArray<bool> decoded = new(ChunksPerBatch, Allocator.Persistent);
			Awaitable<bool>[] uploads = new Awaitable<bool>[ChunksPerBatch];
			JobHandle decoding = default;
			int uploaded = 0;
			scanner.BeginRestore();
			try
			{
				for (int i = 0; i < ChunksPerBatch; i++)
					voxels[i] = new NativeArray<EnvScanner.Voxel>(VoxelsPerChunk, Allocator.Persistent);

				for (int start = 0; start < indices.Length; start += ChunksPerBatch)
				{
					if (cleared || token.IsCancellationRequested || !scanner) break;
					int n = math.min(ChunksPerBatch, indices.Length - start);
					for (int i = 0; i < n; i++)
					{
						encoded[i] = new NativeArray<byte>(chunks[indices[start + i]], Allocator.Persistent);
						decoding = JobHandle.CombineDependencies(decoding, TsdfChunkCodec.ScheduleDecode(encoded[i], VoxPerChunkDim, voxels[i], decoded, i));
					}

					while (!decoding.IsCompleted) await Awaitable.NextFrameAsync();
					decoding.Complete();
					for (int i = 0; i < n; i++) encoded[i].Dispose();

					if (cleared || token.IsCancellationRequested || !scanner) break;
					for (int i = 0; i < n; i++)
					{
						if (!decoded[i]) Debug.LogWarning($"[{nameof(EnvScan)}] chunk {indices[start + i]} did not decode: skipped");
						else uploads[i] = scanner.UploadChunkAsync(indices[start + i], voxels[i]);
					}
					for (int i = 0; i < n; i++)
						if (decoded[i] && await uploads[i]) uploaded++;
				}
			}
			finally
			{
				if (scanner) scanner.EndRestore();
				decoding.Complete();
				if (scanner) scanner.Cleared -= OnCleared;
				for (int i = 0; i < ChunksPerBatch; i++)
				{
					if (voxels[i].IsCreated) voxels[i].Dispose();
					if (encoded[i].IsCreated) encoded[i].Dispose();
				}
				decoded.Dispose();
			}

			if (uploaded > 0 && !cleared && !token.IsCancellationRequested && scanner) scanner.RaiseScanRestored();
			return uploaded;
		}

		private void ThrowIfIncompatible(EnvScanner scanner)
		{
			string why = Incompatibility(scanner);
			if (why != null) throw new InvalidOperationException($"scan not made on this scanner's grid: {why}");
		}

		/// <summary>An empty scan on <paramref name="scanner"/>'s grid.</summary>
		public static EnvScan NewFor(EnvScanner scanner) => new()
		{
			VoxSize = scanner.VoxSize,
			DistanceTruncationBand = scanner.DistanceTruncationBand,
			VoxPerChunkDim = scanner.VoxPerChunkDim,
			ChunkTableDims = scanner.ChunkTableDims,
			OriginOffset = scanner.OriginOffset
		};

		// ---- files ---------------------------------------------------------------

		/// <summary>
		/// Where scans are kept by default: EnvScans/ beside Assets in the editor (outside
		/// the asset database), persistent data elsewhere
		/// </summary>
		public static string DefaultDirectory =>
			Application.isEditor
				? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "EnvScans"))
				: Path.Combine(Application.persistentDataPath, "EnvScans");

		/// <summary>A bare name resolves into <see cref="DefaultDirectory"/> with the extension added.</summary>
		public static string ResolvePath(string pathOrName)
		{
			string path = Path.IsPathRooted(pathOrName) || pathOrName.Contains('/') || pathOrName.Contains('\\')
				? pathOrName
				: Path.Combine(DefaultDirectory, pathOrName);
			return Path.HasExtension(path) ? path : path + Extension;
		}

		/// <summary>Writes the scan; returns the full path written.</summary>
		public string Save(string pathOrName)
		{
			string path = Path.GetFullPath(ResolvePath(pathOrName));
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			using FileStream file = File.Create(path);
			Write(file);
			return path;
		}

		/// <summary>Writes the scan to <paramref name="stream"/>. Any thread.</summary>
		public void Write(Stream stream)
		{
			SavedAtUtc = DateTime.UtcNow;
			using BinaryWriter w = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);

			w.Write(Magic);
			w.Write(Version);
			w.Write(VoxSize);
			w.Write(DistanceTruncationBand);
			w.Write(VoxPerChunkDim);
			Write(w, ChunkTableDims);
			Write(w, OriginOffset);
			w.Write(Label ?? "");
			w.Write(SavedAtUtc.Ticks);
			Write(w, TrackingSpace);
			Write(w, Head);
			for (int i = 0; i < 16; i++) w.Write(SensorCorrection[i]);

			// chunk table order, so the same scan always writes the same file; indices as gaps
			List<int> indices = new(chunks.Keys);
			indices.Sort();
			WriteVarint(w, indices.Count);
			int previous = -1;
			foreach (int index in indices)
			{
				byte[] coded = chunks[index];
				WriteVarint(w, index - previous);
				WriteVarint(w, coded.Length);
				w.Write(coded);
				previous = index;
			}
		}

		public static EnvScan Load(string pathOrName, int expectedChunkDim = 0)
		{
			string path = ResolvePath(pathOrName);
			using FileStream file = File.OpenRead(path);
			return Read(file, path, expectedChunkDim);
		}

		/// <summary>Reads a scan from <paramref name="stream"/>, of this version or the gzipped raw one. Any thread.</summary>
		public static EnvScan Read(Stream stream, string name = "scan", int expectedChunkDim = 0)
		{
			int first = stream.ReadByte(), second = stream.ReadByte();
			if (second < 0) throw new EndOfStreamException(name);
			stream.Seek(-2, SeekOrigin.Current);
			bool gzipped = first == 0x1F && second == 0x8B;
			using Stream source = gzipped ? new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true) : null;
			using BinaryReader r = new(source ?? stream, System.Text.Encoding.UTF8, leaveOpen: true);

			if (r.ReadUInt32() != Magic) throw new InvalidDataException($"{name} is not an env scan");
			int version = r.ReadInt32();
			if (version != (gzipped ? GzippedRawVersion : Version)) throw new InvalidDataException($"{name}: unsupported env scan version {version}");

			EnvScan scan = new()
			{
				VoxSize = r.ReadSingle(),
				DistanceTruncationBand = r.ReadSingle(),
				VoxPerChunkDim = r.ReadInt32(),
				ChunkTableDims = ReadInt3(r),
				OriginOffset = ReadFloat3(r),
				Label = r.ReadString(),
				SavedAtUtc = new DateTime(r.ReadInt64(), DateTimeKind.Utc),
				TrackingSpace = ReadPose(r),
				Head = ReadPose(r)
			};

			int dim = scan.VoxPerChunkDim;
			int3 table = scan.ChunkTableDims;
			if (dim < 8 || (dim & (dim - 1)) != 0 || (long)dim * dim > int.MaxValue / EnvScanner.Voxel.stride / dim ||
				math.any(table <= 0) || (long)table.x * table.y > int.MaxValue / table.z ||
				!math.isfinite(scan.VoxSize) || scan.VoxSize <= 0 ||
				!math.isfinite(scan.DistanceTruncationBand) || scan.DistanceTruncationBand <= 0 ||
				!math.all(math.isfinite(scan.OriginOffset)))
				throw new InvalidDataException($"{name}: invalid scan grid");
			if (expectedChunkDim != 0 && expectedChunkDim != dim)
				throw new InvalidDataException($"{name}: chunk size {dim} differs from the scanner's {expectedChunkDim}");

			Matrix4x4 k = default;
			for (int i = 0; i < 16; i++) k[i] = r.ReadSingle();
			scan.SensorCorrection = k;

			int tableLength = table.x * table.y * table.z;
			int count = gzipped ? r.ReadInt32() : ReadVarint(r);
			if (count < 0 || count > tableLength) throw new InvalidDataException($"{name}: invalid chunk count {count}");
			if (gzipped) scan.ReadRawChunks(r, name, tableLength, count);
			else scan.ReadCodedChunks(r, name, tableLength, count);
			return scan;
		}

		private void ReadCodedChunks(BinaryReader r, string name, int tableLength, int count)
		{
			int index = -1;
			for (int c = 0; c < count; c++)
			{
				int gap = ReadVarint(r);
				if (gap == 0 || gap > tableLength - 1 - index) throw new InvalidDataException($"{name}: invalid chunk address at {c}");
				index += gap;
				int length = ReadVarint(r);
				if (length < 4 || length > TsdfChunkCodec.MaxEncodedLength(VoxelsPerChunk))
					throw new InvalidDataException($"{name}: invalid coded length {length} at chunk {c}");
				if (length > r.BaseStream.Length - r.BaseStream.Position)
					throw new EndOfStreamException($"{name}: truncated at chunk {c}/{count}");
				byte[] coded = r.ReadBytes(length);
				if (coded.Length != length) throw new EndOfStreamException($"{name}: truncated at chunk {c}/{count}");
				chunks[index] = coded;
			}
		}

		private void ReadRawChunks(BinaryReader r, string name, int tableLength, int count)
		{
			if (count == 0) return;
			int byteCount = VoxelsPerChunk * EnvScanner.Voxel.stride;
			using NativeArray<EnvScanner.Voxel> voxels = new(VoxelsPerChunk, Allocator.Persistent);
			using NativeList<byte> coded = new(4096, Allocator.Persistent);
			for (int c = 0; c < count; c++)
			{
				int index = r.ReadInt32();
				if ((uint)index >= tableLength || chunks.ContainsKey(index))
					throw new InvalidDataException($"{name}: invalid chunk address {index}");
				byte[] bytes = r.ReadBytes(byteCount);
				if (bytes.Length != byteCount) throw new EndOfStreamException($"{name}: truncated at chunk {c}/{count}");
				voxels.Reinterpret<byte>(EnvScanner.Voxel.stride).CopyFrom(bytes);
				TsdfChunkCodec.Encode(voxels, VoxPerChunkDim, coded);
				chunks[index] = coded.AsArray().ToArray();
			}
		}

		public override string ToString()
		{
			(int3 min, int3 max) = ChunkBounds;
			Pose4 frame = ScanFrame;
			return $"'{Label}' {chunks.Count} chunks ({CodedBytes / 1024} KB) {(chunks.Count > 0 ? $"{min}..{max}" : "")} frame {frame} head ({Head.position.x:F2}, {Head.position.y:F2}, {Head.position.z:F2}) saved {SavedAtUtc:u}";
		}

		private static void Write(BinaryWriter w, int3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
		private static void Write(BinaryWriter w, float3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }

		private static void Write(BinaryWriter w, Pose p)
		{
			Write(w, (float3)p.position);
			w.Write(p.rotation.x); w.Write(p.rotation.y); w.Write(p.rotation.z); w.Write(p.rotation.w);
		}

		private static void WriteVarint(BinaryWriter w, int value)
		{
			uint v = (uint)value;
			while (v >= 0x80)
			{
				w.Write((byte)(v | 0x80));
				v >>= 7;
			}
			w.Write((byte)v);
		}

		private static int ReadVarint(BinaryReader r)
		{
			uint v = 0;
			for (int shift = 0; shift < 35; shift += 7)
			{
				byte b = r.ReadByte();
				if (shift == 28 && b > 7) throw new InvalidDataException("scan length exceeds Int32");
				v |= (uint)(b & 0x7F) << shift;
				if (b < 0x80) return (int)v;
			}
			throw new InvalidDataException("malformed length");
		}

		private static int3 ReadInt3(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
		private static float3 ReadFloat3(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

		private static Pose ReadPose(BinaryReader r) =>
			new(ReadFloat3(r), new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
	}
}
