using System;
using System.Collections.Generic;
using Anaglyph.XR.VisualLocalization;
using Unity.Mathematics;
using UnityEngine;
using Utilities.XR;

namespace Anaglyph.XR.SharedSpaces
{
	/// <summary>
	/// Samples nearby landmarks in yellow, recent tracks in green and alignment matches in cyan.
	/// White lines show the walk and knot axes, green lines show connections between knots.
	/// </summary>
	public sealed class VisualAlignmentDebugView : IDisposable
	{
		public static bool ShowFeatures;
		public static bool ShowGraph;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => ShowFeatures = ShowGraph = false;

		private const float RefreshSeconds = 0.25f, NearbyRadius = 6f, MatchedSeconds = 2f;
		private const float DotSize = 0.02f, KnotAxisLength = 0.2f;
		private const int MaxNearbyDots = 512, MaxTrackedDots = 256, MaxAlignedDots = 256;

		private readonly VisualLocalizer localizer;
		private readonly KeyframeGraph graph;
		private readonly Dictionary<int, float> matchedAt = new(), alignedAt = new();
		private readonly HashSet<int> seen = new();
		private readonly List<int> expired = new();
		private readonly List<Landmark> nearby = new(), matched = new(), aligned = new();
		private readonly List<Vector3> nearbyDots = new(), matchedDots = new(), alignedDots = new();
		private readonly List<Vector3> walkLines = new(), matchLines = new();
		private float nextGraphRefresh, nextFeatureRefresh;

		public VisualAlignmentDebugView(VisualLocalizer localizer, KeyframeGraph graph)
		{
			this.localizer = localizer;
			this.graph = graph;
#if XR_GIZMOS
			localizer.KeyframeAdded += OnKeyframeAdded;
			localizer.Map.Cleared += OnMapCleared;
			graph.LandmarkMatched += OnLandmarkAligned;
#endif
		}

		public void Dispose()
		{
			graph.LandmarkMatched -= OnLandmarkAligned;
			if (!localizer) return;
			localizer.KeyframeAdded -= OnKeyframeAdded;
			localizer.Map.Cleared -= OnMapCleared;
		}

		[System.Diagnostics.Conditional("XR_GIZMOS")]
		public void Draw(Vector3 head)
		{
			if (ShowGraph)
			{
				if (Time.unscaledTime >= nextGraphRefresh)
				{
					nextGraphRefresh = Time.unscaledTime + RefreshSeconds;
					walkLines.Clear();
					matchLines.Clear();
					graph.AddDebugLines(walkLines, matchLines, KnotAxisLength, head, NearbyRadius);
				}
				XRGizmos.DrawLineSegments(walkLines, Color.white);
				XRGizmos.DrawLineSegments(matchLines, Color.green);
			}

			if (!ShowFeatures) return;
			if (Time.unscaledTime >= nextFeatureRefresh)
			{
				nextFeatureRefresh = Time.unscaledTime + RefreshSeconds;
				RefreshFeatures(head);
			}

			XRGizmos.DrawPointSet(nearbyDots, Color.yellow, DotSize);
			XRGizmos.DrawPointSet(matchedDots, Color.green, DotSize);
			XRGizmos.DrawPointSet(alignedDots, Color.cyan, DotSize);
		}

		private void OnKeyframeAdded(VisualKeyframe keyframe)
		{
			if (!ShowFeatures) return;
			float now = Time.unscaledTime;
			foreach (int landmark in keyframe.landmarks)
				if (landmark >= 0) matchedAt[landmark] = now;
		}

		private void OnLandmarkAligned(int landmark) => alignedAt[landmark] = Time.unscaledTime;

		private void OnMapCleared()
		{
			matchedAt.Clear();
			alignedAt.Clear();
			nextGraphRefresh = nextFeatureRefresh = 0;
		}

		private void RefreshFeatures(Vector3 head)
		{
			ForgetExpired(matchedAt);
			ForgetExpired(alignedAt);
			VisualMap map = localizer.Map;
			seen.Clear();
			for (int i = 0; i < map.Keyframes.Count; i++)
			{
				VisualKeyframe keyframe = map.Keyframes[i];
				if (!keyframe.original || (keyframe.camera.position - head).sqrMagnitude > NearbyRadius * NearbyRadius) continue;
				foreach (int id in keyframe.landmarks)
				{
					if (id < 0 || !seen.Add(id) || alignedAt.ContainsKey(id)) continue;
					if (!map.TryGetLandmark(id, out Landmark landmark) || !graph.IsRanged(landmark)) continue;
					(matchedAt.ContainsKey(id) ? matched : nearby).Add(landmark);
				}
			}

			foreach (int id in alignedAt.Keys)
				if (map.TryGetLandmark(id, out Landmark landmark)) aligned.Add(landmark);

			PlaceSample(nearby, nearbyDots, MaxNearbyDots);
			PlaceSample(matched, matchedDots, MaxTrackedDots);
			PlaceSample(aligned, alignedDots, MaxAlignedDots);
		}

		private void ForgetExpired(Dictionary<int, float> landmarkTimes)
		{
			float cutoff = Time.unscaledTime - MatchedSeconds;
			expired.Clear();
			foreach ((int landmark, float at) in landmarkTimes)
				if (at < cutoff) expired.Add(landmark);
			foreach (int landmark in expired) landmarkTimes.Remove(landmark);
		}

		private void PlaceSample(List<Landmark> candidates, List<Vector3> dots, int limit)
		{
			dots.Clear();
			int count = Mathf.Min(limit, candidates.Count);
			for (int i = 0; i < count; i++)
			{
				Landmark landmark = candidates[(int)((long)i * candidates.Count / count)];
				if (landmark.inverseDepth <= 0 || !landmark.TryPlace(localizer.Anchoring, out float3 origin, out float3 direction)) continue;
				float3 point = origin + direction / landmark.inverseDepth;
				if (math.all(math.isfinite(point))) dots.Add(point);
			}
			candidates.Clear();
		}
	}
}
