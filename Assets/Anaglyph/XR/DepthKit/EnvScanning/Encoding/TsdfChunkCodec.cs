using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Anaglyph.XR.DepthKit.EnvScanning.Encoding
{
	/// <summary>
	/// Lossless coding of one chunk's voxels for storage: an adaptive binary range coder
	/// whose probabilities are chosen by the voxel's already coded neighbors. Each voxel is
	/// never integrated, free space (the band's far end), or near a surface; counts are
	/// coded against the neighbor's count, surface distances as the error of a predictor
	/// from the neighbors. A never-integrated voxel decodes with the value integration
	/// leaves it, sbyte.MaxValue. Chunks are coded alone so any number can run at once.
	/// </summary>
	public static class TsdfChunkCodec
	{
		public static void Encode(NativeArray<EnvScanner.Voxel> voxels, int voxPerChunkDim, NativeList<byte> encoded) =>
			new EncodeJob { Voxels = voxels, Dim = voxPerChunkDim, Encoded = encoded }.Run();

		public static JobHandle ScheduleEncode(NativeArray<EnvScanner.Voxel> voxels, int voxPerChunkDim, NativeList<byte> encoded, bool omitEmpty = false) =>
			new EncodeJob { Voxels = voxels, Dim = voxPerChunkDim, Encoded = encoded, OmitEmpty = omitEmpty }.Schedule();

		// Each voxel codes up to three flags and two bytes. Each bit shifts out at most two bytes.
		internal static long MaxEncodedLength(int voxelCount) => 19L * 2 * voxelCount + 5;

		public static bool Decode(NativeArray<byte> encoded, int voxPerChunkDim, NativeArray<EnvScanner.Voxel> voxels)
		{
			using NativeArray<bool> success = new(1, Allocator.TempJob);
			new DecodeJob { Encoded = encoded, Dim = voxPerChunkDim, Voxels = voxels, Success = success }.Run();
			return success[0];
		}

		/// <summary>Decodes on a worker; whether it worked lands in <paramref name="success"/>[<paramref name="slot"/>], which jobs running at once may share.</summary>
		public static JobHandle ScheduleDecode(NativeArray<byte> encoded, int voxPerChunkDim, NativeArray<EnvScanner.Voxel> voxels, NativeArray<bool> success, int slot) =>
			new DecodeJob { Encoded = encoded, Dim = voxPerChunkDim, Voxels = voxels, Success = success, Slot = slot }.Schedule();

		private const sbyte FreeValue = sbyte.MaxValue;
		private const int Empty = 0, Free = 1, Surface = 2;

		// class: is-empty and is-free bits under the x/y/z neighbors' classes
		private const int ClassContexts = 27;
		// count: whether it is the neighbors' median, under the class, which neighbors agree and the median;
		// when it is not, count - 1 as an 8-bit tree under the class and the median
		private const int CountHitContexts = 2 * 8 * 17;
		private const int CountMissContexts = 2 * 17;
		// surface distance: the predictor's error as an 8-bit tree, under the neighbors' spread and how many are near a surface
		private const int ResidualContexts = 12 * 4;

		private const int ClassBase = 0;
		private const int CountHitBase = ClassBase + ClassContexts * 2;
		private const int CountMissBase = CountHitBase + CountHitContexts;
		private const int ResidualBase = CountMissBase + CountMissContexts * 256;
		private const int ProbabilityCount = ResidualBase + ResidualContexts * 256;

		/// <summary>What the voxels coded before one tell about it: those a step back on x, y and z, and diagonally between them.</summary>
		private struct Neighborhood
		{
			public int classX, classY, classZ;
			public int countX, countY, countZ;
			public int x, y, z, xy, xz, yz;

			public static Neighborhood Of(NativeArray<EnvScanner.Voxel> voxels, int dim, int i, int x, int y, int z)
			{
				int row = dim, slice = dim * dim;
				Neighborhood n = default;
				n.classX = x > 0 ? ClassOf(voxels[i - 1]) : Empty;
				n.classY = y > 0 ? ClassOf(voxels[i - row]) : Empty;
				n.classZ = z > 0 ? ClassOf(voxels[i - slice]) : Empty;
				n.countX = x > 0 ? voxels[i - 1].count : 0;
				n.countY = y > 0 ? voxels[i - row].count : 0;
				n.countZ = z > 0 ? voxels[i - slice].count : 0;
				n.x = x > 0 ? ValueOf(voxels[i - 1]) : FreeValue;
				n.y = y > 0 ? ValueOf(voxels[i - row]) : FreeValue;
				n.z = z > 0 ? ValueOf(voxels[i - slice]) : FreeValue;
				n.xy = x > 0 && y > 0 ? ValueOf(voxels[i - row - 1]) : FreeValue;
				n.xz = x > 0 && z > 0 ? ValueOf(voxels[i - slice - 1]) : FreeValue;
				n.yz = y > 0 && z > 0 ? ValueOf(voxels[i - slice - row]) : FreeValue;
				return n;
			}

			public int ClassContext => classX * 9 + classY * 3 + classZ;

			public int PredictedCount => Median(countX, countY, countZ);

			public int CountHitContext(int cls)
			{
				int agree = (countX == countY ? 1 : 0) | (countY == countZ ? 2 : 0) | (countX == countZ ? 4 : 0);
				return ((cls - 1) * 8 + agree) * 17 + math.min(PredictedCount, 16);
			}

			public int CountMissContext(int cls) => (cls - 1) * 17 + math.min(PredictedCount, 16);

			// the median of the median edge detector on each plane through the voxel
			public int PredictedValue => Median(EdgeDetector(x, y, xy), EdgeDetector(x, z, xz), EdgeDetector(y, z, yz));

			public int ResidualContext
			{
				get
				{
					int spread = math.abs(x - y) + math.abs(x - z);
					int bucket = math.min(32 - math.lzcnt(spread), 11);
					int near = (classX == Surface ? 1 : 0) + (classY == Surface ? 1 : 0) + (classZ == Surface ? 1 : 0);
					return bucket * 4 + near;
				}
			}
		}

		private static int ClassOf(EnvScanner.Voxel v) => v.IsEmpty ? Empty : v.value == FreeValue ? Free : Surface;
		private static int ValueOf(EnvScanner.Voxel v) => v.IsEmpty ? FreeValue : v.value;

		private static int Median(int a, int b, int c) => math.max(math.min(a, b), math.min(math.max(a, b), c));

		// the neighbor along an edge, the plane through three neighbors elsewhere
		private static int EdgeDetector(int a, int b, int c)
		{
			if (c >= math.max(a, b)) return math.min(a, b);
			if (c <= math.min(a, b)) return math.max(a, b);
			return a + b - c;
		}

		private static byte ZigZag(int residual)
		{
			sbyte r = (sbyte)residual;
			return (byte)((r << 1) ^ (r >> 7));
		}

		private static int UnZigZag(byte z) => (sbyte)((z >> 1) ^ -(z & 1));

		[BurstCompile]
		private struct EncodeJob : IJob
		{
			[ReadOnly] public NativeArray<EnvScanner.Voxel> Voxels;
			public int Dim;
			public NativeList<byte> Encoded;
			public bool OmitEmpty;

			public void Execute()
			{
				Encoded.Clear();
				if (OmitEmpty)
				{
					int first = 0;
					while (first < Voxels.Length && Voxels[first].IsEmpty) first++;
					if (first == Voxels.Length) return;
				}
				NativeArray<ushort> p = NewProbabilities();
				RangeEncoder rc = RangeEncoder.Create(Encoded);

				for (int z = 0, i = 0; z < Dim; z++)
				for (int y = 0; y < Dim; y++)
				for (int x = 0; x < Dim; x++, i++)
				{
					Neighborhood n = Neighborhood.Of(Voxels, Dim, i, x, y, z);
					EnvScanner.Voxel v = Voxels[i];
					int cls = ClassOf(v);
					int classAt = ClassBase + n.ClassContext * 2;
					rc.Encode(p, classAt, cls == Empty ? 1 : 0);
					if (cls == Empty) continue;
					rc.Encode(p, classAt + 1, cls == Free ? 1 : 0);

					bool predicted = v.count == n.PredictedCount;
					rc.Encode(p, CountHitBase + n.CountHitContext(cls), predicted ? 1 : 0);
					if (!predicted) rc.EncodeTree(p, CountMissBase + n.CountMissContext(cls) * 256, v.count - 1);
					if (cls == Free) continue;

					rc.EncodeTree(p, ResidualBase + n.ResidualContext * 256, ZigZag(v.value - n.PredictedValue));
				}

				rc.Flush();
				p.Dispose();
			}
		}

		[BurstCompile]
		private struct DecodeJob : IJob
		{
			[ReadOnly] public NativeArray<byte> Encoded;
			public int Dim;
			public NativeArray<EnvScanner.Voxel> Voxels;
			[NativeDisableContainerSafetyRestriction] public NativeArray<bool> Success;
			public int Slot;

			public void Execute()
			{
				Success[Slot] = false;
				if (Voxels.Length != Dim * Dim * Dim) return;

				NativeArray<ushort> p = NewProbabilities();
				RangeDecoder rc = RangeDecoder.Create(Encoded);

				for (int z = 0, i = 0; z < Dim; z++)
				for (int y = 0; y < Dim; y++)
				for (int x = 0; x < Dim; x++, i++)
				{
					Neighborhood n = Neighborhood.Of(Voxels, Dim, i, x, y, z);
					int classAt = ClassBase + n.ClassContext * 2;
					if (rc.Decode(p, classAt) == 1)
					{
						Voxels[i] = new EnvScanner.Voxel(FreeValue, 0);
						continue;
					}
					int cls = rc.Decode(p, classAt + 1) == 1 ? Free : Surface;

					int count = rc.Decode(p, CountHitBase + n.CountHitContext(cls)) == 1
						? n.PredictedCount
						: rc.DecodeTree(p, CountMissBase + n.CountMissContext(cls) * 256) + 1;
					if (cls == Free)
					{
						Voxels[i] = new EnvScanner.Voxel(FreeValue, (byte)count);
						continue;
					}

					int residual = UnZigZag((byte)rc.DecodeTree(p, ResidualBase + n.ResidualContext * 256));
					Voxels[i] = new EnvScanner.Voxel((sbyte)(n.PredictedValue + residual), (byte)count);
				}

				Success[Slot] = !rc.Overran;
				p.Dispose();
			}
		}

		private static NativeArray<ushort> NewProbabilities()
		{
			NativeArray<ushort> p = new(ProbabilityCount * 2, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
			for (int i = 0; i < ProbabilityCount; i++)
			{
				p[i * 2] = RangeEncoder.Half;
				p[i * 2 + 1] = 0;
			}
			return p;
		}

		// a context's probability of a zero bit, then how many bits it has seen: it learns at
		// 1/2, 1/4 … of the gap while new, so a chunk's sparse contexts settle in a few voxels
		private const int SlowestAdaptation = 7;

		private static void Adapt(NativeArray<ushort> p, int at, int bit)
		{
			int slot = at * 2;
			int seen = p[slot + 1];
			int shift = math.min(seen + 1, SlowestAdaptation);
			int prob = p[slot];
			p[slot] = (ushort)(bit == 0 ? prob + ((RangeEncoder.One - prob) >> shift) : prob - (prob >> shift));
			if (seen < SlowestAdaptation) p[slot + 1] = (ushort)(seen + 1);
		}

		// ---- binary range coder (the LZMA scheme with 15-bit probabilities: carry through a cached byte) ----

		private struct RangeEncoder
		{
			public const int ProbabilityBits = 15;
			public const ushort Half = 1 << (ProbabilityBits - 1);
			public const int One = 1 << ProbabilityBits;
			private const uint Top = 1u << 24;

			private NativeList<byte> output;
			private ulong low;
			private uint range;
			private byte cache;
			private long cacheSize;

			public static RangeEncoder Create(NativeList<byte> output) => new()
			{
				output = output, low = 0, range = uint.MaxValue, cache = 0, cacheSize = 1
			};

			public void Encode(NativeArray<ushort> p, int at, int bit)
			{
				uint bound = (range >> ProbabilityBits) * p[at * 2];
				if (bit == 0) range = bound;
				else
				{
					low += bound;
					range -= bound;
				}
				Adapt(p, at, bit);
				while (range < Top)
				{
					range <<= 8;
					ShiftLow();
				}
			}

			public void EncodeTree(NativeArray<ushort> p, int at, int symbol)
			{
				int node = 1;
				for (int bit = 7; bit >= 0; bit--)
				{
					int b = (symbol >> bit) & 1;
					Encode(p, at + node, b);
					node = (node << 1) | b;
				}
			}

			private void ShiftLow()
			{
				if (low < 0xFF000000ul || low > 0xFFFFFFFFul)
				{
					byte carry = (byte)(low >> 32);
					byte temp = cache;
					do
					{
						output.Add((byte)(temp + carry));
						temp = 0xFF;
					} while (--cacheSize != 0);
					cache = (byte)(low >> 24);
				}
				cacheSize++;
				low = (low & 0x00FFFFFFul) << 8;
			}

			public void Flush()
			{
				for (int i = 0; i < 5; i++) ShiftLow();
			}
		}

		private struct RangeDecoder
		{
			private const uint Top = 1u << 24;

			private NativeArray<byte> input;
			private int position;
			private uint range;
			private uint code;

			private int bytesPastEnd;

			// the encoder leaves its last pending byte, always zero, unwritten; reading
			// further than that means the data was truncated or is not this codec's
			public bool Overran => bytesPastEnd > 1;

			public static RangeDecoder Create(NativeArray<byte> input)
			{
				RangeDecoder d = new() { input = input, range = uint.MaxValue };
				for (int i = 0; i < 5; i++) d.code = (d.code << 8) | d.Next();
				return d;
			}

			private byte Next()
			{
				if (position < input.Length) return input[position++];
				bytesPastEnd++;
				return 0;
			}

			public int Decode(NativeArray<ushort> p, int at)
			{
				uint bound = (range >> RangeEncoder.ProbabilityBits) * p[at * 2];
				int bit;
				if (code < bound)
				{
					range = bound;
					bit = 0;
				}
				else
				{
					code -= bound;
					range -= bound;
					bit = 1;
				}
				Adapt(p, at, bit);
				while (range < Top)
				{
					range <<= 8;
					code = (code << 8) | Next();
				}
				return bit;
			}

			public int DecodeTree(NativeArray<ushort> p, int at)
			{
				int node = 1;
				for (int i = 0; i < 8; i++) node = (node << 1) | Decode(p, at + node);
				return node - 256;
			}
		}
	}
}
