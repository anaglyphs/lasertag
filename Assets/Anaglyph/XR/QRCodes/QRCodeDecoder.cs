using System;
using System.Collections.Generic;
using System.Text;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.QRCodes
{
	/// <summary>
	/// Burst-accelerated ISO/IEC 18004 QR Code decoder (Versions 1–10, ECC levels L/M/Q/H).
	/// Runs adaptive/global binarization, finder pattern detection, and perspective grid sampling
	/// in Burst jobs on <see cref="NativeArray{Byte}"/> buffers.
	/// </summary>
	public static class QRCodeDecoder
	{
		private const int FormatMask = 0x5412;
		private const int MaxFinderCandidates = 64;
		private const int RowsPerBatch = 16;
		private const float AlignmentSearchModules = 8f;
		private const int MaxAlignmentCandidates = 3;
		private const int MaxPixelCount = int.MaxValue / 255; // keeps the summed-area table within int

		private static readonly int[] FormatDecodeTable = BuildFormatTable();
		private static readonly byte[] GfExp = BuildGfExp();
		private static readonly byte[] GfLog = BuildGfLog();

		private readonly struct EcBlocks
		{
			public readonly int ecPerBlock;
			public readonly int g1Blocks;
			public readonly int g1Data;
			public readonly int g2Blocks;
			public readonly int g2Data;

			public EcBlocks(int ecPerBlock, int g1Blocks, int g1Data, int g2Blocks = 0, int g2Data = 0)
			{
				this.ecPerBlock = ecPerBlock;
				this.g1Blocks = g1Blocks;
				this.g1Data = g1Data;
				this.g2Blocks = g2Blocks;
				this.g2Data = g2Data;
			}
		}

		// Indexed by [version - 1, eccFormatIndex] where eccFormatIndex is formatBits >> 3:
		// 0 = M, 1 = L, 2 = H, 3 = Q
		private static readonly EcBlocks[,] VersionEcTable =
		{
			// V1
			{ new(10, 1, 16), new(7, 1, 19), new(17, 1, 9), new(13, 1, 13) },
			// V2
			{ new(16, 1, 28), new(10, 1, 34), new(28, 1, 16), new(22, 1, 22) },
			// V3
			{ new(26, 1, 44), new(15, 1, 55), new(22, 2, 13), new(18, 2, 17) },
			// V4
			{ new(18, 2, 32), new(20, 1, 80), new(16, 4, 9), new(26, 2, 24) },
			// V5
			{ new(24, 2, 43), new(26, 1, 108), new(22, 2, 11, 2, 12), new(18, 2, 15, 2, 16) },
			// V6
			{ new(16, 4, 27), new(18, 2, 68), new(28, 4, 15), new(24, 4, 19) },
			// V7
			{ new(18, 4, 31), new(20, 2, 78), new(26, 4, 13, 1, 14), new(18, 2, 14, 4, 15) },
			// V8
			{ new(22, 2, 38, 2, 39), new(24, 2, 97), new(26, 4, 14, 2, 15), new(22, 4, 18, 2, 19) },
			// V9
			{ new(22, 3, 36, 2, 37), new(30, 2, 116), new(24, 4, 12, 4, 13), new(20, 4, 16, 4, 17) },
			// V10
			{ new(26, 4, 43, 1, 44), new(18, 2, 68, 2, 69), new(28, 6, 15, 2, 16), new(24, 6, 19, 2, 20) },
		};

		private struct FinderCenter
		{
			public float x;
			public float y;
			public float moduleSize;
			public int count;
		}

		/// <summary>
		/// Attempts to locate and decode a QR code from a managed 8-bit grayscale buffer (row-major, top-to-bottom).
		/// </summary>
		public static bool TryDecode(ReadOnlySpan<byte> grayscale, int width, int height, out string text)
		{
			text = null;
			int pixelCount = width * height;
			if (width < 21 || height < 21 || grayscale.Length < pixelCount)
				return false;

			using NativeArray<byte> nativeGray = new(pixelCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
			grayscale.Slice(0, pixelCount).CopyTo(nativeGray.AsSpan());
			return TryDecode(nativeGray, width, height, out text);
		}

		/// <summary>
		/// Attempts to locate and decode a QR code from a native 8-bit grayscale buffer (row-major, top-to-bottom)
		/// using Burst-compiled binarization, finder pattern detection, and grid sampling.
		/// </summary>
		public static bool TryDecode(NativeArray<byte> grayscale, int width, int height, out string text)
		{
			text = null;
			int pixelCount = width * height;
			if (width < 21 || height < 21 || pixelCount > MaxPixelCount || !grayscale.IsCreated || grayscale.Length < pixelCount)
				return false;

			using NativeArray<int> integral = new((width + 1) * (height + 1), Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
			using NativeArray<byte> binary = new(pixelCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
			using NativeArray<FinderCenter> centers = new(MaxFinderCandidates, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
			using NativeArray<int> centerCount = new(1, Allocator.TempJob, NativeArrayOptions.ClearMemory);

			int radius = math.clamp(math.min(width, height) / 16, 8, 40);

			// Adaptive local thresholding (Burst) -> finder pattern scan (Burst)
			JobHandle integralHandle = new BuildIntegralImageJob
			{
				Gray = grayscale,
				Integral = integral,
				Width = width,
				Height = height,
			}.Schedule();

			JobHandle adaptiveHandle = new AdaptiveThresholdJob
			{
				Gray = grayscale,
				Integral = integral,
				Binary = binary,
				Width = width,
				Height = height,
				Radius = radius,
			}.Schedule(height, RowsPerBatch, integralHandle);

			JobHandle finderHandle = new FindFinderPatternsJob
			{
				Binary = binary,
				Width = width,
				Height = height,
				Centers = centers,
				CenterCount = centerCount,
			}.Schedule(adaptiveHandle);

			finderHandle.Complete();

			if (TryDecodeFromCenters(binary, width, height, centers, centerCount[0], out text))
				return true;

			// Fallback: global mid-range threshold (Burst) for very clean / synthetic images
			using NativeArray<int> threshold = new(1, Allocator.TempJob, NativeArrayOptions.ClearMemory);

			JobHandle minMaxHandle = new ComputeGlobalThresholdJob
			{
				Gray = grayscale,
				PixelCount = pixelCount,
				Threshold = threshold,
			}.Schedule();

			JobHandle globalHandle = new GlobalThresholdJob
			{
				Gray = grayscale,
				Binary = binary,
				Width = width,
				Threshold = threshold,
			}.Schedule(height, RowsPerBatch, minMaxHandle);

			JobHandle globalFinderHandle = new FindFinderPatternsJob
			{
				Binary = binary,
				Width = width,
				Height = height,
				Centers = centers,
				CenterCount = centerCount,
			}.Schedule(globalHandle);

			globalFinderHandle.Complete();

			return TryDecodeFromCenters(binary, width, height, centers, centerCount[0], out text);
		}

		/// <summary>Decodes directly from a boolean module matrix (useful for unit tests).</summary>
		public static bool TryDecodeModules(bool[,] modules, out string text)
		{
			text = null;
			int size = modules.GetLength(0);
			if (size != modules.GetLength(1) || size < 21 || (size - 17) % 4 != 0)
				return false;

			int version = (size - 17) / 4;
			if (version < 1 || version > 10)
				return false;

			if (!TryReadFormatInfo(modules, out int eccIndex, out int mask))
				return false;

			byte[] rawCodewords = ReadCodewords(modules, version, mask);
			return TryDecodeCodewords(rawCodewords, version, eccIndex, out text);
		}

		private static bool TryDecodeFromCenters(NativeArray<byte> binary, int width, int height,
			NativeArray<FinderCenter> nativeCenters, int count, out string text)
		{
			text = null;
			if (count < 3)
				return false;

			List<FinderCenter> centers = new(count);
			for (int i = 0; i < count; i++)
				centers.Add(nativeCenters[i]);

			centers.Sort((a, b) => b.count.CompareTo(a.count));
			int limit = Math.Min(centers.Count, 6);

			for (int i = 0; i < limit - 2; i++)
			{
				for (int j = i + 1; j < limit - 1; j++)
				{
					for (int k = j + 1; k < limit; k++)
					{
						if (TryDecodeFromTriple(binary, width, height, centers[i], centers[j], centers[k], out text))
							return true;
					}
				}
			}

			return false;
		}

		private static bool TryDecodeFromTriple(NativeArray<byte> binary, int width, int height,
			FinderCenter a, FinderCenter b, FinderCenter c, out string text)
		{
			text = null;

			OrderFinderPatterns(a, b, c, out FinderCenter bottomLeft, out FinderCenter topLeft, out FinderCenter topRight);

			float moduleSize = (bottomLeft.moduleSize + topLeft.moduleSize + topRight.moduleSize) / 3f;
			if (moduleSize < 1f) return false;

			float topDist = Distance(topLeft, topRight);
			float leftDist = Distance(topLeft, bottomLeft);
			int estimatedDim = Mathf.RoundToInt(((topDist + leftDist) / (2f * moduleSize)) + 7f);

			// Snap to nearest valid QR dimension (21, 25, 29, ..., 57)
			int mod4 = estimatedDim & 3;
			if (mod4 == 0) estimatedDim++;
			else if (mod4 == 2) estimatedDim--;
			else if (mod4 == 3) estimatedDim -= 2;

			if (estimatedDim < 21 || estimatedDim > 57)
				return false;

			int[] dims = { estimatedDim, estimatedDim - 4, estimatedDim + 4 };
			foreach (int dim in dims)
			{
				if (dim < 21 || dim > 57) continue;
				int version = (dim - 17) / 4;

				float brEstX = topRight.x - topLeft.x + bottomLeft.x;
				float brEstY = topRight.y - topLeft.y + bottomLeft.y;

				if (version >= 2)
				{
					float scale = (dim - 7f - 3f) / (dim - 7f);
					float estAlignX = topLeft.x + (brEstX - topLeft.x) * scale;
					float estAlignY = topLeft.y + (brEstY - topLeft.y) * scale;
					List<Vector2> candidates = FindAlignmentCandidates(binary, width, height, estAlignX, estAlignY, moduleSize);
					int tries = Math.Min(candidates.Count, MaxAlignmentCandidates);
					for (int i = 0; i < tries; i++)
					{
						if (TrySampleAndDecode(binary, width, height, dim, topLeft, topRight, bottomLeft,
							    candidates[i].x, candidates[i].y, dim - 6.5f, out text))
							return true;
					}
				}

				if (TrySampleAndDecode(binary, width, height, dim, topLeft, topRight, bottomLeft, brEstX, brEstY, dim - 3.5f, out text))
					return true;
			}

			return false;
		}

		private static bool TrySampleAndDecode(NativeArray<byte> binary, int width, int height, int dim,
			FinderCenter topLeft, FinderCenter topRight, FinderCenter bottomLeft,
			float bottomRightX, float bottomRightY, float bottomRightModule, out string text)
		{
			PerspectiveTransform transform = PerspectiveTransform.QuadToQuad(
				3.5f, 3.5f,
				dim - 3.5f, 3.5f,
				bottomRightModule, bottomRightModule,
				3.5f, dim - 3.5f,
				topLeft.x, topLeft.y,
				topRight.x, topRight.y,
				bottomRightX, bottomRightY,
				bottomLeft.x, bottomLeft.y);

			bool[,] modules = SampleGrid(binary, width, height, dim, transform);
			return TryDecodeModules(modules, out text);
		}

		private static bool[,] SampleGrid(NativeArray<byte> binary, int width, int height, int dim, PerspectiveTransform transform)
		{
			using NativeArray<byte> sampled = new(dim * dim, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
			new SampleGridJob
			{
				Binary = binary,
				Width = width,
				Height = height,
				Dim = dim,
				Transform = transform,
				Modules = sampled,
			}.Run();

			bool[,] modules = new bool[dim, dim];
			for (int y = 0; y < dim; y++)
			{
				int row = y * dim;
				for (int x = 0; x < dim; x++)
					modules[y, x] = sampled[row + x] != 0;
			}

			return modules;
		}

		#region Burst Jobs

		[BurstCompile(OptimizeFor = OptimizeFor.Performance)]
		private struct BuildIntegralImageJob : IJob
		{
			[ReadOnly] public NativeArray<byte> Gray;
			public NativeArray<int> Integral;
			public int Width;
			public int Height;

			public void Execute()
			{
				int stride = Width + 1;
				for (int x = 0; x < stride; x++)
					Integral[x] = 0;

				for (int y = 0; y < Height; y++)
				{
					int rowSum = 0;
					int srcRow = y * Width;
					int dstRow = (y + 1) * stride;
					int prevRow = y * stride;
					Integral[dstRow] = 0;
					for (int x = 0; x < Width; x++)
					{
						rowSum += Gray[srcRow + x];
						Integral[dstRow + x + 1] = Integral[prevRow + x + 1] + rowSum;
					}
				}
			}
		}

		[BurstCompile(OptimizeFor = OptimizeFor.Performance)]
		private struct AdaptiveThresholdJob : IJobParallelFor
		{
			[ReadOnly] public NativeArray<byte> Gray;
			[ReadOnly] public NativeArray<int> Integral;
			[WriteOnly, NativeDisableParallelForRestriction] public NativeArray<byte> Binary;
			public int Width;
			public int Height;
			public int Radius;

			public void Execute(int y)
			{
				int stride = Width + 1;
				int y0 = math.max(0, y - Radius);
				int y1 = math.min(Height - 1, y + Radius);
				int row0 = y0 * stride;
				int row1 = (y1 + 1) * stride;
				int outRow = y * Width;
				long rowCount = y1 - y0 + 1;

				for (int x = 0; x < Width; x++)
				{
					int x0 = math.max(0, x - Radius);
					int x1 = math.min(Width - 1, x + Radius);
					long sum = Integral[row1 + x1 + 1] - Integral[row0 + x1 + 1]
					           - Integral[row1 + x0] + Integral[row0 + x0];
					long count = (x1 - x0 + 1) * rowCount;
					Binary[outRow + x] = (byte)(Gray[outRow + x] * count * 100 < sum * 90 ? 1 : 0);
				}
			}
		}

		[BurstCompile(OptimizeFor = OptimizeFor.Performance)]
		private struct ComputeGlobalThresholdJob : IJob
		{
			[ReadOnly] public NativeArray<byte> Gray;
			public int PixelCount;
			[WriteOnly] public NativeArray<int> Threshold;

			public void Execute()
			{
				int min = 255;
				int max = 0;
				int step = math.max(1, PixelCount / 4096);
				for (int i = 0; i < PixelCount; i += step)
				{
					byte v = Gray[i];
					if (v < min) min = v;
					if (v > max) max = v;
				}
				Threshold[0] = (min + max) >> 1;
			}
		}

		[BurstCompile(OptimizeFor = OptimizeFor.Performance)]
		private struct GlobalThresholdJob : IJobParallelFor
		{
			[ReadOnly] public NativeArray<byte> Gray;
			[WriteOnly, NativeDisableParallelForRestriction] public NativeArray<byte> Binary;
			[ReadOnly] public NativeArray<int> Threshold;
			public int Width;

			public void Execute(int y)
			{
				int t = Threshold[0];
				int row = y * Width;
				for (int x = 0; x < Width; x++)
					Binary[row + x] = (byte)(Gray[row + x] < t ? 1 : 0);
			}
		}

		[BurstCompile(OptimizeFor = OptimizeFor.Performance)]
		private struct FindFinderPatternsJob : IJob
		{
			[ReadOnly] public NativeArray<byte> Binary;
			public int Width;
			public int Height;
			public NativeArray<FinderCenter> Centers;
			public NativeArray<int> CenterCount;

			public void Execute()
			{
				int skip = math.max(1, math.min(Width, Height) / 160);
				int count = 0;

				for (int y = skip - 1; y < Height; y += skip)
				{
					int s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
					int currentState = 0;
					int rowOffset = y * Width;

					for (int x = 0; x < Width; x++)
					{
						if (Binary[rowOffset + x] != 0)
						{
							if ((currentState & 1) == 1)
								currentState++;
							IncrementState(ref s0, ref s1, ref s2, ref s3, ref s4, currentState);
						}
						else
						{
							if ((currentState & 1) == 0)
							{
								if (currentState == 4)
								{
									if (FoundPatternCross(s0, s1, s2, s3, s4))
									{
										HandlePossibleCenter(s0, s1, s2, s3, s4, y, x, ref count);
										currentState = 0;
										s0 = s1 = s2 = s3 = s4 = 0;
									}
									else
									{
										s0 = s2;
										s1 = s3;
										s2 = s4;
										s3 = 1;
										s4 = 0;
										currentState = 3;
									}
								}
								else
								{
									currentState++;
									IncrementState(ref s0, ref s1, ref s2, ref s3, ref s4, currentState);
								}
							}
							else
							{
								IncrementState(ref s0, ref s1, ref s2, ref s3, ref s4, currentState);
							}
						}
					}

					if (FoundPatternCross(s0, s1, s2, s3, s4))
						HandlePossibleCenter(s0, s1, s2, s3, s4, y, Width, ref count);
				}

				CenterCount[0] = count;
			}

			private static void IncrementState(ref int s0, ref int s1, ref int s2, ref int s3, ref int s4, int state)
			{
				switch (state)
				{
					case 0: s0++; break;
					case 1: s1++; break;
					case 2: s2++; break;
					case 3: s3++; break;
					default: s4++; break;
				}
			}

			private static bool FoundPatternCross(int s0, int s1, int s2, int s3, int s4)
			{
				if (s0 == 0 || s1 == 0 || s2 == 0 || s3 == 0 || s4 == 0)
					return false;

				int total = s0 + s1 + s2 + s3 + s4;
				if (total < 7) return false;

				float moduleSize = total / 7f;
				float maxVar = moduleSize * 0.55f;

				return math.abs(moduleSize - s0) < maxVar &&
				       math.abs(moduleSize - s1) < maxVar &&
				       math.abs(3f * moduleSize - s2) < 3f * maxVar &&
				       math.abs(moduleSize - s3) < maxVar &&
				       math.abs(moduleSize - s4) < maxVar;
			}

			private void HandlePossibleCenter(int s0, int s1, int s2, int s3, int s4, int row, int colEnd, ref int count)
			{
				int total = s0 + s1 + s2 + s3 + s4;
				float centerX = colEnd - s4 - s3 - s2 * 0.5f;

				float centerY = CrossCheckVertical(row, (int)centerX, s2, total);
				if (math.isnan(centerY)) return;

				centerX = CrossCheckHorizontal((int)centerX, (int)centerY, s2, total);
				if (math.isnan(centerX)) return;

				float moduleSize = total / 7f;
				for (int i = 0; i < count; i++)
				{
					FinderCenter c = Centers[i];
					if (math.abs(centerY - c.y) <= moduleSize && math.abs(centerX - c.x) <= moduleSize)
					{
						int n = c.count + 1;
						c.x = (c.count * c.x + centerX) / n;
						c.y = (c.count * c.y + centerY) / n;
						c.moduleSize = (c.count * c.moduleSize + moduleSize) / n;
						c.count = n;
						Centers[i] = c;
						return;
					}
				}

				if (count < Centers.Length)
				{
					Centers[count] = new FinderCenter { x = centerX, y = centerY, moduleSize = moduleSize, count = 1 };
					count++;
				}
			}

			private float CrossCheckVertical(int startRow, int centerCol, int maxCount, int originalTotal)
			{
				if (centerCol < 0 || centerCol >= Width) return float.NaN;
				int s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
				int r = startRow;

				while (r >= 0 && Binary[r * Width + centerCol] != 0) { s2++; r--; }
				if (r < 0) return float.NaN;
				while (r >= 0 && Binary[r * Width + centerCol] == 0 && s1 <= maxCount) { s1++; r--; }
				if (r < 0 || s1 > maxCount) return float.NaN;
				while (r >= 0 && Binary[r * Width + centerCol] != 0 && s0 <= maxCount) { s0++; r--; }
				if (s0 > maxCount) return float.NaN;

				r = startRow + 1;
				while (r < Height && Binary[r * Width + centerCol] != 0) { s2++; r++; }
				if (r == Height) return float.NaN;
				while (r < Height && Binary[r * Width + centerCol] == 0 && s3 < maxCount) { s3++; r++; }
				if (r == Height || s3 >= maxCount) return float.NaN;
				while (r < Height && Binary[r * Width + centerCol] != 0 && s4 < maxCount) { s4++; r++; }
				if (s4 >= maxCount) return float.NaN;

				int total = s0 + s1 + s2 + s3 + s4;
				if (5 * math.abs(total - originalTotal) >= 2 * originalTotal) return float.NaN;
				return FoundPatternCross(s0, s1, s2, s3, s4) ? r - s4 - s3 - s2 * 0.5f : float.NaN;
			}

			private float CrossCheckHorizontal(int startCol, int centerRow, int maxCount, int originalTotal)
			{
				if (centerRow < 0 || centerRow >= Height) return float.NaN;
				int s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
				int rowOffset = centerRow * Width;
				int c = startCol;

				while (c >= 0 && Binary[rowOffset + c] != 0) { s2++; c--; }
				if (c < 0) return float.NaN;
				while (c >= 0 && Binary[rowOffset + c] == 0 && s1 <= maxCount) { s1++; c--; }
				if (c < 0 || s1 > maxCount) return float.NaN;
				while (c >= 0 && Binary[rowOffset + c] != 0 && s0 <= maxCount) { s0++; c--; }
				if (s0 > maxCount) return float.NaN;

				c = startCol + 1;
				while (c < Width && Binary[rowOffset + c] != 0) { s2++; c++; }
				if (c == Width) return float.NaN;
				while (c < Width && Binary[rowOffset + c] == 0 && s3 < maxCount) { s3++; c++; }
				if (c == Width || s3 >= maxCount) return float.NaN;
				while (c < Width && Binary[rowOffset + c] != 0 && s4 < maxCount) { s4++; c++; }
				if (s4 >= maxCount) return float.NaN;

				int total = s0 + s1 + s2 + s3 + s4;
				if (5 * math.abs(total - originalTotal) >= 2 * originalTotal) return float.NaN;
				return FoundPatternCross(s0, s1, s2, s3, s4) ? c - s4 - s3 - s2 * 0.5f : float.NaN;
			}
		}

		[BurstCompile(OptimizeFor = OptimizeFor.Performance)]
		private struct SampleGridJob : IJob
		{
			[ReadOnly] public NativeArray<byte> Binary;
			public int Width;
			public int Height;
			public int Dim;
			public PerspectiveTransform Transform;
			[WriteOnly] public NativeArray<byte> Modules;

			public void Execute()
			{
				for (int y = 0; y < Dim; y++)
				{
					float fy = y + 0.5f;
					int row = y * Dim;
					for (int x = 0; x < Dim; x++)
					{
						Transform.Transform(x + 0.5f, fy, out float px, out float py);
						int ix = (int)math.floor(px);
						int iy = (int)math.floor(py);
						Modules[row + x] = (byte)(ix >= 0 && ix < Width && iy >= 0 && iy < Height
							? Binary[iy * Width + ix]
							: 0);
					}
				}
			}
		}

		#endregion

		private static void OrderFinderPatterns(FinderCenter a, FinderCenter b, FinderCenter c,
			out FinderCenter bottomLeft, out FinderCenter topLeft, out FinderCenter topRight)
		{
			float ab = Distance(a, b);
			float bc = Distance(b, c);
			float ac = Distance(a, c);

			FinderCenter pointA, pointB, pointC;
			if (bc >= ab && bc >= ac) { pointB = a; pointA = b; pointC = c; }
			else if (ac >= bc && ac >= ab) { pointB = b; pointA = a; pointC = c; }
			else { pointB = c; pointA = a; pointC = b; }

			float cross = (pointC.x - pointB.x) * (pointA.y - pointB.y) -
			              (pointC.y - pointB.y) * (pointA.x - pointB.x);
			if (cross < 0)
				(pointA, pointC) = (pointC, pointA);

			bottomLeft = pointA;
			topLeft = pointB;
			topRight = pointC;
		}

		/// <summary>
		/// Finds alignment patterns near the estimate, nearest first. The estimate assumes no perspective,
		/// so under a strong tilt it can be several modules off.
		/// </summary>
		private static List<Vector2> FindAlignmentCandidates(NativeArray<byte> binary, int width, int height,
			float estX, float estY, float moduleSize)
		{
			List<Vector2> found = new();
			int allowance = Mathf.CeilToInt(moduleSize * AlignmentSearchModules);
			int minX = Math.Max(0, (int)estX - allowance);
			int maxX = Math.Min(width - 1, (int)estX + allowance);
			int minY = Math.Max(0, (int)estY - allowance);
			int maxY = Math.Min(height - 1, (int)estY + allowance);
			if (maxX - minX < 3 || maxY - minY < 3) return found;

			int[] sc = new int[3];
			for (int y = minY; y <= maxY; y++)
			{
				// The center row reads light, dark (the center module), light.
				Array.Clear(sc, 0, 3);
				int rowOffset = y * width;
				int x = minX;
				while (x <= maxX && binary[rowOffset + x] != 0) x++;
				int state = 0;

				for (; x <= maxX; x++)
				{
					if (binary[rowOffset + x] == 0)
					{
						if (state == 1) state = 2;
						sc[state]++;
					}
					else
					{
						if (state == 0) state = 1;
						else if (state == 2)
						{
							AddAlignCandidate(binary, width, height, sc, x, y, moduleSize, found);
							sc[0] = sc[2];
							sc[1] = 1;
							sc[2] = 0;
							state = 1;
							continue;
						}
						sc[state]++;
					}
				}

				if (state == 2)
					AddAlignCandidate(binary, width, height, sc, maxX + 1, y, moduleSize, found);
			}

			Vector2 estimate = new(estX, estY);
			found.Sort((a, b) => (a - estimate).sqrMagnitude.CompareTo((b - estimate).sqrMagnitude));
			return found;
		}

		private static void AddAlignCandidate(NativeArray<byte> binary, int width, int height, int[] sc,
			int runEnd, int row, float moduleSize, List<Vector2> found)
		{
			if (!FoundAlignCross(sc, moduleSize)) return;
			float cx = runEnd - sc[2] - sc[1] * 0.5f;
			float cy = CrossCheckAlignVertical(binary, width, height, row, (int)cx, sc[1] * 2, sc[0] + sc[1] + sc[2], moduleSize);
			if (float.IsNaN(cy) || !HasAlignmentRings(binary, width, height, (int)cx, (int)cy, moduleSize)) return;

			Vector2 center = new(cx, cy);
			foreach (Vector2 existing in found)
				if ((existing - center).sqrMagnitude <= moduleSize * moduleSize)
					return;
			found.Add(center);
		}

		/// <summary>
		/// A lone dark data module also reads light-dark-light across, so this checks the outer dark ring
		/// in all four directions as well.
		/// </summary>
		private static bool HasAlignmentRings(NativeArray<byte> binary, int width, int height, int cx, int cy, float moduleSize) =>
			RingRunsMatch(binary, width, height, cx, cy, 1, 0, moduleSize) &&
			RingRunsMatch(binary, width, height, cx, cy, -1, 0, moduleSize) &&
			RingRunsMatch(binary, width, height, cx, cy, 0, 1, moduleSize) &&
			RingRunsMatch(binary, width, height, cx, cy, 0, -1, moduleSize);

		private static bool RingRunsMatch(NativeArray<byte> binary, int width, int height,
			int x, int y, int dx, int dy, float moduleSize)
		{
			int limit = Mathf.CeilToInt(moduleSize * 2f) + 1;
			int centerHalf = CountRun(binary, width, height, ref x, ref y, dx, dy, true, limit);
			int lightRing = CountRun(binary, width, height, ref x, ref y, dx, dy, false, limit);
			int darkRing = CountRun(binary, width, height, ref x, ref y, dx, dy, true, limit);
			// The dark ring can run on into dark data modules, so only its start is checked.
			float min = moduleSize * 0.4f;
			float max = moduleSize * 1.6f + 1f;
			return centerHalf <= moduleSize + 1f &&
			       lightRing >= min && lightRing <= max &&
			       darkRing >= min;
		}

		private static int CountRun(NativeArray<byte> binary, int width, int height,
			ref int x, ref int y, int dx, int dy, bool dark, int limit)
		{
			int count = 0;
			while (count <= limit && x >= 0 && x < width && y >= 0 && y < height &&
			       (binary[y * width + x] != 0) == dark)
			{
				count++;
				x += dx;
				y += dy;
			}
			return count;
		}

		private static bool FoundAlignCross(int[] sc, float moduleSize)
		{
			float maxVar = moduleSize * 0.55f;
			for (int i = 0; i < 3; i++)
				if (Math.Abs(moduleSize - sc[i]) >= maxVar)
					return false;
			return true;
		}

		private static float CrossCheckAlignVertical(NativeArray<byte> binary, int width, int height,
			int startRow, int centerCol, int maxCount, int originalTotal, float moduleSize)
		{
			if (centerCol < 0 || centerCol >= width) return float.NaN;
			int[] sc = new int[3];
			int r = startRow;
			while (r >= 0 && binary[r * width + centerCol] != 0 && sc[1] <= maxCount) { sc[1]++; r--; }
			if (r < 0 || sc[1] > maxCount) return float.NaN;
			while (r >= 0 && binary[r * width + centerCol] == 0 && sc[0] <= maxCount) { sc[0]++; r--; }
			if (sc[0] > maxCount) return float.NaN;

			r = startRow + 1;
			while (r < height && binary[r * width + centerCol] != 0 && sc[1] <= maxCount) { sc[1]++; r++; }
			if (r == height || sc[1] > maxCount) return float.NaN;
			while (r < height && binary[r * width + centerCol] == 0 && sc[2] <= maxCount) { sc[2]++; r++; }
			if (sc[2] > maxCount) return float.NaN;

			int total = sc[0] + sc[1] + sc[2];
			if (5 * Math.Abs(total - originalTotal) >= 2 * originalTotal) return float.NaN;
			return FoundAlignCross(sc, moduleSize) ? r - sc[2] - sc[1] * 0.5f : float.NaN;
		}

		private static bool TryReadFormatInfo(bool[,] modules, out int eccIndex, out int mask)
		{
			int size = modules.GetLength(0);

			int bits1 = 0;
			for (int i = 0; i <= 5; i++) bits1 |= (modules[i, 8] ? 1 : 0) << i;
			bits1 |= (modules[7, 8] ? 1 : 0) << 6;
			bits1 |= (modules[8, 8] ? 1 : 0) << 7;
			bits1 |= (modules[8, 7] ? 1 : 0) << 8;
			for (int i = 9; i < 15; i++) bits1 |= (modules[8, 14 - i] ? 1 : 0) << i;

			int bits2 = 0;
			for (int i = 0; i < 8; i++) bits2 |= (modules[8, size - 1 - i] ? 1 : 0) << i;
			for (int i = 8; i < 15; i++) bits2 |= (modules[size - 15 + i, 8] ? 1 : 0) << i;

			int bestFormat = -1;
			int bestDiff = 4;

			for (int candidate = 0; candidate < 32; candidate++)
			{
				int encoded = FormatDecodeTable[candidate];
				int d1 = PopCount(bits1 ^ encoded);
				if (d1 < bestDiff) { bestDiff = d1; bestFormat = candidate; }
				int d2 = PopCount(bits2 ^ encoded);
				if (d2 < bestDiff) { bestDiff = d2; bestFormat = candidate; }
			}

			if (bestFormat < 0)
			{
				eccIndex = 0;
				mask = 0;
				return false;
			}

			eccIndex = (bestFormat >> 3) & 3;
			mask = bestFormat & 7;
			return true;
		}

		private static byte[] ReadCodewords(bool[,] modules, int version, int mask)
		{
			int size = modules.GetLength(0);
			bool[,] isFunction = BuildFunctionMask(size, version);

			List<byte> codewords = new();
			int currentByte = 0;
			int bitsRead = 0;

			for (int right = size - 1; right >= 1; right -= 2)
			{
				if (right == 6) right = 5;
				for (int vert = 0; vert < size; vert++)
				{
					bool upward = ((right + 1) & 2) == 0;
					int y = upward ? size - 1 - vert : vert;
					for (int j = 0; j < 2; j++)
					{
						int x = right - j;
						if (isFunction[y, x]) continue;
						bool bit = modules[y, x];
						if (QRCodeEncoder.ShouldInvert(mask, x, y)) bit = !bit;
						currentByte = (currentByte << 1) | (bit ? 1 : 0);
						bitsRead++;
						if (bitsRead == 8)
						{
							codewords.Add((byte)currentByte);
							currentByte = 0;
							bitsRead = 0;
						}
					}
				}
			}

			return codewords.ToArray();
		}

		private static bool[,] BuildFunctionMask(int size, int version)
		{
			bool[,] f = new bool[size, size];

			for (int i = 0; i < size; i++) { f[6, i] = true; f[i, 6] = true; }

			for (int y = 0; y < 9; y++)
				for (int x = 0; x < 9; x++) f[y, x] = true;
			for (int y = 0; y < 9; y++)
				for (int x = size - 8; x < size; x++) f[y, x] = true;
			for (int y = size - 8; y < size; y++)
				for (int x = 0; x < 9; x++) f[y, x] = true;

			int[] coords = QRCodeEncoder.AlignmentCoords[version - 1];
			int n = coords.Length;
			for (int i = 0; i < n; i++)
			{
				for (int j = 0; j < n; j++)
				{
					if ((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)) continue;
					for (int dy = -2; dy <= 2; dy++)
						for (int dx = -2; dx <= 2; dx++)
							f[coords[i] + dy, coords[j] + dx] = true;
				}
			}

			if (version >= 7)
			{
				for (int i = 0; i < 6; i++)
				{
					for (int j = 0; j < 3; j++)
					{
						f[i, size - 11 + j] = true;
						f[size - 11 + j, i] = true;
					}
				}
			}

			return f;
		}

		private static bool TryDecodeCodewords(byte[] raw, int version, int eccIndex, out string text)
		{
			text = null;
			EcBlocks ec = VersionEcTable[version - 1, eccIndex];
			int totalBlocks = ec.g1Blocks + ec.g2Blocks;
			int totalData = ec.g1Blocks * ec.g1Data + ec.g2Blocks * ec.g2Data;
			int expectedTotal = totalData + totalBlocks * ec.ecPerBlock;
			if (raw.Length < expectedTotal) return false;

			byte[][] blocks = new byte[totalBlocks][];
			int[] dataLens = new int[totalBlocks];
			int maxDataLen = 0;

			for (int i = 0; i < totalBlocks; i++)
			{
				int dl = i < ec.g1Blocks ? ec.g1Data : ec.g2Data;
				dataLens[i] = dl;
				blocks[i] = new byte[dl + ec.ecPerBlock];
				if (dl > maxDataLen) maxDataLen = dl;
			}

			int rawPos = 0;
			for (int col = 0; col < maxDataLen; col++)
			{
				for (int b = 0; b < totalBlocks; b++)
				{
					if (col < dataLens[b])
						blocks[b][col] = raw[rawPos++];
				}
			}

			for (int col = 0; col < ec.ecPerBlock; col++)
			{
				for (int b = 0; b < totalBlocks; b++)
					blocks[b][dataLens[b] + col] = raw[rawPos++];
			}

			byte[] data = new byte[totalData];
			int dataPos = 0;
			for (int b = 0; b < totalBlocks; b++)
			{
				if (!TryReedSolomonCorrect(blocks[b], ec.ecPerBlock))
					return false;
				Array.Copy(blocks[b], 0, data, dataPos, dataLens[b]);
				dataPos += dataLens[b];
			}

			return TryParsePayload(data, version, out text);
		}

		private static bool TryReedSolomonCorrect(byte[] received, int ecCount)
		{
			int n = received.Length;
			byte[] syndromes = new byte[ecCount];
			bool hasError = false;

			for (int i = 0; i < ecCount; i++)
			{
				byte eval = 0;
				byte alphaI = GfExp[i];
				for (int j = 0; j < n; j++)
					eval = (byte)(GfMul(eval, alphaI) ^ received[j]);
				syndromes[i] = eval;
				if (eval != 0) hasError = true;
			}

			if (!hasError) return true;

			byte[] sigma = new byte[ecCount + 1];
			byte[] oldSigma = new byte[ecCount + 1];
			sigma[0] = 1;
			oldSigma[0] = 1;
			int L = 0;
			int shift = 1;
			byte b = 1;

			for (int r = 0; r < ecCount; r++)
			{
				byte delta = syndromes[r];
				for (int i = 1; i <= L; i++)
					delta ^= GfMul(sigma[i], syndromes[r - i]);

				if (delta == 0)
				{
					shift++;
				}
				else
				{
					byte[] temp = (byte[])sigma.Clone();
					byte coef = GfDiv(delta, b);
					for (int i = 0; i + shift <= ecCount; i++)
						sigma[i + shift] ^= GfMul(coef, oldSigma[i]);

					if (2 * L <= r)
					{
						L = r + 1 - L;
						oldSigma = temp;
						b = delta;
						shift = 1;
					}
					else
					{
						shift++;
					}
				}
			}

			if (L > ecCount / 2) return false;

			byte[] omega = new byte[ecCount];
			for (int i = 0; i < ecCount; i++)
			{
				byte sum = 0;
				for (int j = 0; j <= Math.Min(i, L); j++)
					sum ^= GfMul(sigma[j], syndromes[i - j]);
				omega[i] = sum;
			}

			int found = 0;
			for (int i = 0; i < n; i++)
			{
				int exp = (n - 1 - i) % 255;
				byte xInv = GfExp[(255 - exp) % 255];

				byte eval = 0;
				byte pow = 1;
				for (int j = 0; j <= L; j++)
				{
					eval ^= GfMul(sigma[j], pow);
					pow = GfMul(pow, xInv);
				}

				if (eval != 0) continue;

				byte deriv = 0;
				byte dPow = 1;
				for (int j = 1; j <= L; j += 2)
				{
					deriv ^= GfMul(sigma[j], dPow);
					dPow = GfMul(dPow, GfMul(xInv, xInv));
				}

				if (deriv == 0) return false;

				byte num = 0;
				byte oPow = 1;
				for (int j = 0; j < ecCount; j++)
				{
					num ^= GfMul(omega[j], oPow);
					oPow = GfMul(oPow, xInv);
				}

				byte magnitude = GfMul(GfExp[exp], GfDiv(num, deriv));
				received[i] ^= magnitude;
				found++;
			}

			return found == L;
		}

		private static bool TryParsePayload(byte[] data, int version, out string text)
		{
			text = null;
			BitReader reader = new(data);
			StringBuilder sb = new();

			while (reader.Remaining >= 4)
			{
				int mode = reader.Read(4);
				if (mode == 0) break;

				if (mode == 0b0100)
				{
					int countBits = version <= 9 ? 8 : 16;
					if (reader.Remaining < countBits) return false;
					int count = reader.Read(countBits);
					if (reader.Remaining < count * 8) return false;
					byte[] bytes = new byte[count];
					for (int i = 0; i < count; i++) bytes[i] = (byte)reader.Read(8);
					sb.Append(Encoding.UTF8.GetString(bytes));
				}
				else if (mode == 0b0010)
				{
					const string table = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";
					int countBits = version <= 9 ? 9 : 11;
					if (reader.Remaining < countBits) return false;
					int count = reader.Read(countBits);
					while (count >= 2)
					{
						if (reader.Remaining < 11) return false;
						int v = reader.Read(11);
						if (v / 45 >= table.Length) return false;
						sb.Append(table[v / 45]);
						sb.Append(table[v % 45]);
						count -= 2;
					}
					if (count == 1)
					{
						if (reader.Remaining < 6) return false;
						int v = reader.Read(6);
						if (v >= table.Length) return false;
						sb.Append(table[v]);
					}
				}
				else if (mode == 0b0001)
				{
					int countBits = version <= 9 ? 10 : 12;
					if (reader.Remaining < countBits) return false;
					int count = reader.Read(countBits);
					while (count >= 3)
					{
						if (reader.Remaining < 10) return false;
						int v = reader.Read(10);
						if (v >= 1000) return false;
						sb.Append(v.ToString("D3"));
						count -= 3;
					}
					if (count == 2)
					{
						if (reader.Remaining < 7) return false;
						int v = reader.Read(7);
						if (v >= 100) return false;
						sb.Append(v.ToString("D2"));
					}
					else if (count == 1)
					{
						if (reader.Remaining < 4) return false;
						int v = reader.Read(4);
						if (v >= 10) return false;
						sb.Append(v);
					}
				}
				else if (mode == 0b0111)
				{
					if (reader.Remaining < 8) return false;
					int first = reader.Read(8);
					if ((first & 0x80) != 0)
					{
						if (reader.Remaining < 8) return false;
						reader.Read(8);
						if ((first & 0x40) != 0)
						{
							if (reader.Remaining < 8) return false;
							reader.Read(8);
						}
					}
				}
				else
				{
					return false;
				}
			}

			if (sb.Length == 0) return false;
			text = sb.ToString();
			return true;
		}

		private static float Distance(FinderCenter a, FinderCenter b) =>
			math.sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));

		private static int PopCount(int v)
		{
			int c = 0;
			while (v != 0) { v &= v - 1; c++; }
			return c;
		}

		private static int[] BuildFormatTable()
		{
			int[] table = new int[32];
			for (int data = 0; data < 32; data++)
			{
				int rem = data;
				for (int i = 0; i < 10; i++)
					rem = (rem << 1) ^ ((rem >> 9) * 0x537);
				table[data] = ((data << 10) | rem) ^ FormatMask;
			}
			return table;
		}

		private static byte[] BuildGfExp()
		{
			byte[] exp = new byte[512];
			int x = 1;
			for (int i = 0; i < 255; i++)
			{
				exp[i] = (byte)x;
				exp[i + 255] = (byte)x;
				x <<= 1;
				if ((x & 0x100) != 0) x ^= 0x11D;
			}
			exp[510] = exp[0];
			exp[511] = exp[1];
			return exp;
		}

		private static byte[] BuildGfLog()
		{
			byte[] exp = BuildGfExp();
			byte[] log = new byte[256];
			for (int i = 0; i < 255; i++) log[exp[i]] = (byte)i;
			return log;
		}

		private static byte GfMul(byte a, byte b) =>
			a == 0 || b == 0 ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

		private static byte GfDiv(byte a, byte b) =>
			a == 0 ? (byte)0 : GfExp[GfLog[a] + 255 - GfLog[b]];

		private sealed class BitReader
		{
			private readonly byte[] data;
			private int bitPos;

			public int Remaining => data.Length * 8 - bitPos;

			public BitReader(byte[] data) => this.data = data;

			public int Read(int count)
			{
				int val = 0;
				for (int i = 0; i < count; i++)
				{
					int bit = (data[bitPos >> 3] >> (7 - (bitPos & 7))) & 1;
					val = (val << 1) | bit;
					bitPos++;
				}
				return val;
			}
		}

		private readonly struct PerspectiveTransform
		{
			private readonly float a11, a12, a13, a21, a22, a23, a31, a32, a33;

			private PerspectiveTransform(float a11, float a21, float a31,
				float a12, float a22, float a32, float a13, float a23, float a33)
			{
				this.a11 = a11; this.a12 = a12; this.a13 = a13;
				this.a21 = a21; this.a22 = a22; this.a23 = a23;
				this.a31 = a31; this.a32 = a32; this.a33 = a33;
			}

			public static PerspectiveTransform QuadToQuad(
				float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3,
				float x0p, float y0p, float x1p, float y1p, float x2p, float y2p, float x3p, float y3p)
			{
				PerspectiveTransform qToS = SquareToQuad(x0, y0, x1, y1, x2, y2, x3, y3).Adjoint();
				PerspectiveTransform sToQ = SquareToQuad(x0p, y0p, x1p, y1p, x2p, y2p, x3p, y3p);
				return sToQ.Times(qToS);
			}

			private static PerspectiveTransform SquareToQuad(
				float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3)
			{
				float dx3 = x0 - x1 + x2 - x3;
				float dy3 = y0 - y1 + y2 - y3;
				if (math.abs(dx3) < 1e-6f && math.abs(dy3) < 1e-6f)
				{
					return new PerspectiveTransform(
						x1 - x0, x2 - x1, x0,
						y1 - y0, y2 - y1, y0,
						0f, 0f, 1f);
				}

				float dx1 = x1 - x2, dx2 = x3 - x2;
				float dy1 = y1 - y2, dy2 = y3 - y2;
				float denom = dx1 * dy2 - dx2 * dy1;
				float a13 = (dx3 * dy2 - dx2 * dy3) / denom;
				float a23 = (dx1 * dy3 - dx3 * dy1) / denom;
				return new PerspectiveTransform(
					x1 - x0 + a13 * x1, x3 - x0 + a23 * x3, x0,
					y1 - y0 + a13 * y1, y3 - y0 + a23 * y3, y0,
					a13, a23, 1f);
			}

			private PerspectiveTransform Adjoint() => new(
				a22 * a33 - a23 * a32, a23 * a31 - a21 * a33, a21 * a32 - a22 * a31,
				a13 * a32 - a12 * a33, a11 * a33 - a13 * a31, a12 * a31 - a11 * a32,
				a12 * a23 - a13 * a22, a13 * a21 - a11 * a23, a11 * a22 - a12 * a21);

			private PerspectiveTransform Times(PerspectiveTransform o) => new(
				a11 * o.a11 + a21 * o.a12 + a31 * o.a13,
				a11 * o.a21 + a21 * o.a22 + a31 * o.a23,
				a11 * o.a31 + a21 * o.a32 + a31 * o.a33,
				a12 * o.a11 + a22 * o.a12 + a32 * o.a13,
				a12 * o.a21 + a22 * o.a22 + a32 * o.a23,
				a12 * o.a31 + a22 * o.a32 + a32 * o.a33,
				a13 * o.a11 + a23 * o.a12 + a33 * o.a13,
				a13 * o.a21 + a23 * o.a22 + a33 * o.a23,
				a13 * o.a31 + a23 * o.a32 + a33 * o.a33);

			public void Transform(float x, float y, out float tx, out float ty)
			{
				float denom = a13 * x + a23 * y + a33;
				tx = (a11 * x + a21 * y + a31) / denom;
				ty = (a12 * x + a22 * y + a32) / denom;
			}
		}
	}
}
