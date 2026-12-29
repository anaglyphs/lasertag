using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>
	/// XFeat's own matcher: mutual nearest neighbors by descriptor cosine, in a Burst job
	/// on worker threads. Enough between nearby views of one stretch of tracking, which is
	/// all track building asks for; LighterGlue is kept for the wide-baseline matches of
	/// relocalization. Bad matches that slip through are dropped by each
	/// landmark's triangulation.
	/// </summary>
	public static class MutualNearestMatcher
	{
		/// <summary>
		/// For every feature of <paramref name="a"/>, the index of its mutual nearest
		/// neighbor in <paramref name="b"/> with a cosine of at least
		/// <paramref name="minCosine"/>, or -1; and that cosine as the confidence.
		/// </summary>
		public static async Awaitable<(int[] matches, float[] confidence)> MatchAsync(FeatureSet a, FeatureSet b,
			float minCosine = 0.82f, int rowsPerFrame = DefaultRowsPerFrame, bool includeConfidence = true)
		{
			if (a == null || b == null || a.Count == 0 || b.Count == 0) return (null, null);
			using Query query = new(a, b.Count);
			return await query.MatchAsync(b, minCosine, rowsPerFrame, includeConfidence);
		}

		/// <summary>One view matched against its neighbors in sequence, sharing the query and scratch buffers.</summary>
		internal sealed class Query : IDisposable
		{
			private readonly NativeArray<half> descA, descB;
			private readonly NativeArray<float4> rowsB;
			private readonly NativeArray<int> bestForA, bestForB;
			private readonly NativeArray<float> bestSimForA, bestSimForB;

			public Query(FeatureSet a, int maxNeighborFeatures)
			{
				// A sliced comparison can outlive TempJob's four-frame limit.
				descA = new(a.descriptors, Allocator.Persistent);
				descB = new(maxNeighborFeatures * FeatureSet.DescriptorSize, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				rowsB = new(maxNeighborFeatures * Widths, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				bestForA = new(a.Count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				bestSimForA = new(a.Count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				bestForB = new(maxNeighborFeatures, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				bestSimForB = new(maxNeighborFeatures, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
			}

			public async Awaitable<(int[] matches, float[] confidence)> MatchAsync(FeatureSet b, float minCosine,
				int rowsPerFrame, bool includeConfidence, Func<bool> current = null)
			{
				if (b == null || b.Count == 0) return (null, null);
				int count = bestForA.Length;
				rowsPerFrame = math.clamp(rowsPerFrame, 1, count);
				NativeArray<half>.Copy(b.descriptors, descB, b.Count * FeatureSet.DescriptorSize);
				NativeArray<float4> rows = rowsB.GetSubArray(0, b.Count * Widths);
				NativeArray<int> best = bestForB.GetSubArray(0, b.Count);
				NativeArray<float> similarity = bestSimForB.GetSubArray(0, b.Count);
				JobHandle slice = new PrepareJob { descriptors = descB, rows = rows, best = best, bestSimilarity = similarity }.Schedule();
				try
				{
					for (int row = 0; row < count; row += rowsPerFrame)
					{
						slice = new NearestSliceJob
						{
							descA = descA, rowsB = rows, first = row, end = math.min(row + rowsPerFrame, count),
							bestForA = bestForA, bestSimForA = bestSimForA, bestForB = best, bestSimForB = similarity,
						}.Schedule(slice);
						JobHandle.ScheduleBatchedJobs();
						while (!slice.IsCompleted) await Awaitable.NextFrameAsync();
						slice.Complete();
						if (current != null && !current()) return (null, null);
					}

					int[] matches = new int[count];
					float[] confidence = includeConfidence ? new float[count] : null;
					for (int i = 0; i < count; i++)
					{
						int j = bestForA[i];
						bool mutual = j >= 0 && best[j] == i && bestSimForA[i] >= minCosine;
						matches[i] = mutual ? j : -1;
						if (includeConfidence) confidence[i] = mutual ? bestSimForA[i] : 0;
					}
					return (matches, confidence);
				}
				finally
				{
					slice.Complete();
				}
			}

			public void Dispose()
			{
				descA.Dispose();
				descB.Dispose();
				rowsB.Dispose();
				bestForA.Dispose();
				bestSimForA.Dispose();
				bestForB.Dispose();
				bestSimForB.Dispose();
			}
		}

		// rows of a matched per frame: ~64 × 1000 × 64 multiply-adds, a millisecond or two
		public const int DefaultRowsPerFrame = 64;
		private const int Widths = FeatureSet.DescriptorSize / 4;

		// b's descriptors widened once, not once per multiply; and nothing yet the best of any row of it
		[BurstCompile]
		private struct PrepareJob : IJob
		{
			[ReadOnly] public NativeArray<half> descriptors;
			[WriteOnly] public NativeArray<float4> rows;
			[WriteOnly] public NativeArray<int> best;
			[WriteOnly] public NativeArray<float> bestSimilarity;

			public void Execute()
			{
				for (int i = 0; i < rows.Length; i++)
				{
					int at = i * 4;
					rows[i] = new float4(descriptors[at], descriptors[at + 1], descriptors[at + 2], descriptors[at + 3]);
				}

				for (int j = 0; j < best.Length; j++)
				{
					best[j] = -1;
					bestSimilarity[j] = -2;
				}
			}
		}

		// Two independent dot products share each load of B. Equal scores keep the earlier row.
		internal static void MatchPair(ReadOnlySpan<float4> firstRow, ReadOnlySpan<float4> secondRow,
			NativeArray<float4> rowsB, NativeArray<int> bestForB, NativeArray<float> bestSimForB, int i, int next,
			out int firstIndex, out float firstBest, out int secondIndex, out float secondBest)
		{
			firstBest = secondBest = -2;
			firstIndex = secondIndex = -1;
			for (int j = 0; j < bestForB.Length; j++)
			{
				int start = j * Widths;
				float4 firstSum = 0, secondSum = 0;
				for (int c = 0; c < Widths; c++)
				{
					float4 b = rowsB[start + c];
					firstSum += firstRow[c] * b;
					secondSum += secondRow[c] * b;
				}

				float firstScore = math.csum(firstSum);
				float secondScore = math.csum(secondSum);
				if (firstScore > firstBest)
				{
					firstBest = firstScore;
					firstIndex = j;
				}
				if (secondScore > secondBest)
				{
					secondBest = secondScore;
					secondIndex = j;
				}

				bool secondWins = secondScore > firstScore;
				float score = secondWins ? secondScore : firstScore;
				if (score > bestSimForB[j])
				{
					bestSimForB[j] = score;
					bestForB[j] = secondWins ? next : i;
				}
			}
		}

		// each row of a against all of b once, both directions' best kept in the one pass
		[BurstCompile(FloatMode = FloatMode.Fast)]
		private struct NearestSliceJob : IJob
		{
			[ReadOnly] public NativeArray<half> descA;
			[ReadOnly] public NativeArray<float4> rowsB;
			public int first, end;
			[WriteOnly] public NativeArray<int> bestForA;
			[WriteOnly] public NativeArray<float> bestSimForA;
			[WriteOnly] public NativeArray<int> bestForB;
			public NativeArray<float> bestSimForB;

			public void Execute()
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				FixedString64Bytes traceName = "MutualNearestMatcher.Slice";
				using AndroidTrace trace = new(ref traceName.ElementAt(0));
#endif
				Span<float4> firstRow = stackalloc float4[Widths];
				Span<float4> secondRow = stackalloc float4[Widths];
				for (int i = first; i < end; i += 2)
				{
					int next = math.min(i + 1, end - 1);
					Expand(i, firstRow);
					Expand(next, secondRow);
					MatchPair(firstRow, secondRow, rowsB, bestForB, bestSimForB, i, next,
						out int firstIndex, out float firstBest, out int secondIndex, out float secondBest);

					bestForA[i] = firstIndex;
					bestSimForA[i] = firstBest;
					if (next == i) continue;
					bestForA[next] = secondIndex;
					bestSimForA[next] = secondBest;
				}
			}

			private void Expand(int row, Span<float4> destination)
			{
				for (int c = 0; c < Widths; c++)
				{
					int at = row * FeatureSet.DescriptorSize + c * 4;
					destination[c] = new float4(descA[at], descA[at + 1], descA[at + 2], descA[at + 3]);
				}
			}
		}
	}
}
