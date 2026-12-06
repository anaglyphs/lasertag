using System.IO;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR.DepthKit.EnvScanning.Encoding;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace Anaglyph.LaserTag.Tests
{
	public class TsdfChunkCodecTests
	{
		private const int Dim = 32;

		// a wall at an angle with sensor-like noise, free space in front, unobserved behind and in a corner
		private static NativeArray<EnvScanner.Voxel> SyntheticChunk(uint seed)
		{
			Random random = new(seed);
			NativeArray<EnvScanner.Voxel> voxels = new(Dim * Dim * Dim, Allocator.TempJob);
			for (int z = 0, i = 0; z < Dim; z++)
			for (int y = 0; y < Dim; y++)
			for (int x = 0; x < Dim; x++, i++)
			{
				float distance = (x * 0.8f + y * 0.3f + z * 0.1f - 14f) / 2f;
				bool unobserved = distance < -1.5f || x + y < 4;
				if (unobserved)
				{
					voxels[i] = new EnvScanner.Voxel(sbyte.MaxValue, 0);
					continue;
				}
				float noisy = math.clamp(distance + random.NextFloat(-0.05f, 0.05f), -1f, 1f);
				// settled far from the wall, still filling in near it
				byte count = (byte)(math.abs(distance) > 0.5f ? 16 : random.NextInt(1, 17));
				voxels[i] = new EnvScanner.Voxel((sbyte)math.round(noisy * 127f), count);
			}
			return voxels;
		}

		// every value and count at random: nothing for the model to predict
		private static NativeArray<EnvScanner.Voxel> NoiseChunk(uint seed)
		{
			Random random = new(seed);
			NativeArray<EnvScanner.Voxel> voxels = new(Dim * Dim * Dim, Allocator.TempJob);
			for (int i = 0; i < voxels.Length; i++)
				voxels[i] = new EnvScanner.Voxel((sbyte)random.NextInt(-127, 128), (byte)random.NextInt(0, 255));
			return voxels;
		}

		private static void AssertSame(NativeArray<EnvScanner.Voxel> expected, NativeArray<EnvScanner.Voxel> actual)
		{
			for (int i = 0; i < expected.Length; i++)
			{
				Assert.AreEqual(expected[i].count, actual[i].count, $"count at {i}");
				if (expected[i].count > 0) Assert.AreEqual(expected[i].value, actual[i].value, $"value at {i}");
			}
		}

		[Test]
		public void RoundTripsLosslessly()
		{
			using NativeArray<EnvScanner.Voxel> source = SyntheticChunk(1);
			using NativeList<byte> coded = new(Allocator.Persistent);
			TsdfChunkCodec.Encode(source, Dim, coded);
			using NativeArray<byte> encoded = new(coded.AsArray(), Allocator.TempJob);
			using NativeArray<EnvScanner.Voxel> decoded = new(source.Length, Allocator.Persistent);

			Assert.IsTrue(TsdfChunkCodec.Decode(encoded, Dim, decoded));
			AssertSame(source, decoded);
			Assert.Less(coded.Length, source.Length * EnvScanner.Voxel.stride / 4);
		}

		[Test]
		public void ExtremesRoundTrip()
		{
			using NativeArray<EnvScanner.Voxel> source = NoiseChunk(9);
			using NativeList<byte> coded = new(Allocator.Persistent);
			TsdfChunkCodec.Encode(source, Dim, coded);
			using NativeArray<byte> encoded = new(coded.AsArray(), Allocator.TempJob);
			using NativeArray<EnvScanner.Voxel> decoded = new(source.Length, Allocator.Persistent);

			Assert.IsTrue(TsdfChunkCodec.Decode(encoded, Dim, decoded));
			AssertSame(source, decoded);
		}

		[Test]
		public void TruncatedDataIsRefused()
		{
			using NativeArray<EnvScanner.Voxel> source = SyntheticChunk(2);
			using NativeList<byte> coded = new(Allocator.Persistent);
			TsdfChunkCodec.Encode(source, Dim, coded);
			using NativeArray<byte> cut = new(coded.AsArray().GetSubArray(0, coded.Length / 2), Allocator.TempJob);
			using NativeArray<EnvScanner.Voxel> decoded = new(source.Length, Allocator.Persistent);

			Assert.IsFalse(TsdfChunkCodec.Decode(cut, Dim, decoded));
		}

		/// <summary>A real scan, when one is at hand: the old gzipped file and the coded one hold the same voxels.</summary>
		[Test]
		public void SavedScanRoundTrips()
		{
			string path = Path.GetFullPath(Path.Combine(EnvScan.DefaultDirectory, "codec-sample" + EnvScan.Extension));
			if (!File.Exists(path)) Assert.Ignore($"no sample scan at {path}");

			EnvScan scan = EnvScan.Load(path);
			using MemoryStream stream = new();
			scan.Write(stream);
			stream.Position = 0;
			EnvScan back = EnvScan.Read(stream);

			Assert.AreEqual(scan.ChunkCount, back.ChunkCount);
			Assert.AreEqual(scan.CodedBytes, back.CodedBytes);

			// every chunk of the raw file comes back voxel for voxel
			using FileStream file = File.OpenRead(path);
			if (file.ReadByte() != 0x1F) Assert.Ignore("the sample is not a raw gzipped scan: only the file round trip is checked");
			file.Position = 0;
			using System.IO.Compression.GZipStream gzip = new(file, System.IO.Compression.CompressionMode.Decompress);
			using BinaryReader r = new(gzip);
			r.ReadUInt32(); r.ReadInt32(); r.ReadSingle(); r.ReadSingle();
			int dim = r.ReadInt32();
			for (int i = 0; i < 6; i++) r.ReadInt32();
			r.ReadString(); r.ReadInt64();
			for (int i = 0; i < 7 + 7 + 16; i++) r.ReadSingle();
			int chunks = r.ReadInt32();
			int voxelCount = dim * dim * dim;
			using NativeArray<EnvScanner.Voxel> raw = new(voxelCount, Allocator.Persistent);
			using NativeArray<EnvScanner.Voxel> decoded = new(voxelCount, Allocator.Persistent);
			using NativeList<byte> coded = new(Allocator.Persistent);
			System.Diagnostics.Stopwatch encodeTime = new(), decodeTime = new();
			for (int c = 0; c < chunks; c++)
			{
				r.ReadInt32();
				raw.Reinterpret<byte>(EnvScanner.Voxel.stride).CopyFrom(r.ReadBytes(voxelCount * EnvScanner.Voxel.stride));
				encodeTime.Start();
				TsdfChunkCodec.Encode(raw, dim, coded);
				encodeTime.Stop();
				using NativeArray<byte> encoded = new(coded.AsArray(), Allocator.TempJob);
				decodeTime.Start();
				Assert.IsTrue(TsdfChunkCodec.Decode(encoded, dim, decoded), $"chunk {c}");
				decodeTime.Stop();
				AssertSame(raw, decoded);
			}
			UnityEngine.Debug.Log($"[{nameof(TsdfChunkCodecTests)}] per chunk: encode {encodeTime.Elapsed.TotalMilliseconds / chunks:F2} ms, decode {decodeTime.Elapsed.TotalMilliseconds / chunks:F2} ms");
			UnityEngine.Debug.Log($"[{nameof(TsdfChunkCodecTests)}] {path}: {new FileInfo(path).Length / 1024} KB on disk, {stream.Length / 1024} KB coded, {scan.ChunkCount} chunks");
		}
	}
}
