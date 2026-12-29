using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>Features of one captured frame and where its camera was, in the capturing headset's world.</summary>
	public sealed class VisualQuery
	{
		public FeatureSet features;
		public PinholeCamera intrinsics;
		/// <summary>The camera in the capturing headset's world.</summary>
		public Pose camera;
		public Pose cameraInTrackingSpace;
		/// <summary>The tracking space's world pose at capture, which a correction found for this query applies to.</summary>
		public Pose trackingSpace;
		/// <summary>The pose-graph node the frame was captured under, and the camera relative to it; node 0 when not anchored.</summary>
		public ulong node;
		public Pose cameraInNode;
		public long timestampNs;
		/// <summary>Its <see cref="VisualFrameLog"/> record; 0 when not logged.</summary>
		public int frame;
	}

	/// <summary>
	/// What recent queries of one stretch of tracking matched in the map, for the next to be
	/// solved with: tracking holds the frames' cameras rigidly together over a few seconds, so
	/// their matches add up and the baseline between them pins translation as one view can't.
	/// Clear it when the map or the tracking space is replaced.
	/// </summary>
	public sealed class QueryPool
	{
		/// <summary>Frames a solve stands on at most, the query's own included.</summary>
		public int maxFrames = 4;
		/// <summary>Seconds back a frame may be.</summary>
		public float maxSeconds = 6f;

		private readonly List<(Pose cameraInTrackingSpace, PinholeCamera intrinsics, long timestampNs, List<Correspondence> matches)> earlier = new();
		private int mapGeneration, trackingGeneration;

		internal void Prepare(int map, int tracking)
		{
			if (mapGeneration != map || trackingGeneration != tracking) Clear();
			mapGeneration = map;
			trackingGeneration = tracking;
		}

		public void Clear() => earlier.Clear();

		/// <summary>
		/// The query's camera and the earlier frames' as its tracking space has them, and the
		/// query's matches with theirs, each naming its camera.
		/// </summary>
		public (Pose[] cameras, List<Correspondence> matches) With(VisualQuery query, List<Correspondence> matches) =>
			With(query, matches, out _);

		internal (Pose[] cameras, List<Correspondence> matches) With(VisualQuery query, List<Correspondence> matches, out PinholeCamera[] calibration)
		{
			long oldest = query.timestampNs - (long)(maxSeconds * 1e9);
			earlier.RemoveAll(e => e.timestampNs < oldest || e.timestampNs >= query.timestampNs);

			Pose[] cameras = new Pose[earlier.Count + 1];
			cameras[0] = query.camera;
			calibration = new PinholeCamera[cameras.Length];
			calibration[0] = query.intrinsics;
			List<Correspondence> all = new(matches);
			Pose space = query.trackingSpace;
			for (int i = 0; i < earlier.Count; i++)
			{
				Pose inSpace = earlier[i].cameraInTrackingSpace;
				calibration[i + 1] = earlier[i].intrinsics;
				cameras[i + 1] = new Pose(space.position + space.rotation * inSpace.position, space.rotation * inSpace.rotation);
				foreach (Correspondence match in earlier[i].matches)
				{
					Correspondence c = match;
					c.camera = i + 1;
					all.Add(c);
				}
			}

			return (cameras, all);
		}

		public void Add(VisualQuery query, List<Correspondence> matches)
		{
			if (matches.Count == 0) return;
			earlier.Add((query.cameraInTrackingSpace, query.intrinsics, query.timestampNs, matches));
			if (earlier.Count > maxFrames - 1) earlier.RemoveRange(0, earlier.Count - math.max(0, maxFrames - 1));
		}
	}

	public struct LocalizeOptions
	{
		/// <summary>The query is solved with the frames here, and joins them.</summary>
		public QueryPool pool;
		/// <summary>Views matched, best ranked first and passing over those sighting few landmarks, until enough correspondences have come; 0 for the localizer's usual few.</summary>
		public int maxViews;
		/// <summary>Only other headsets' views are tried: this headset's own are placed by the very alignment being tested.</summary>
		public bool skipOwnViews;
		/// <summary>
		/// Something waits on the answer (a joiner's query, served by the authority): retrieval
		/// and matching run at the urgent pace whatever the localizer's own state.
		/// </summary>
		public bool urgent;
	}

	/// <summary>What a solve stood on, kept when <see cref="VisualLocalizer.KeepSolveInputs"/> asks: for tests that know the truth.</summary>
	public sealed class SolveInputs
	{
		public List<Correspondence> correspondences;
		public Pose[] cameras;
		public PinholeCamera intrinsics;
		public PinholeCamera[] calibration;
		public GravityPnP.Settings settings;
		/// <summary>The tracking space's world pose when the first camera's frame was captured.</summary>
		public Pose trackingSpace;
	}

	/// <summary>A feature a query frame saw, and whether the map recognized it as one of its landmarks.</summary>
	public struct SeenFeature
	{
		/// <summary>Unit ray in the view's camera, Unity axes.</summary>
		public Vector3 ray;
		/// <summary>Meters along the ray to the recognized landmark as the map ranges it, roughly; 0 when unrecognized or unranged.</summary>
		public float range;
		public bool recognized;
	}

	public struct VisualLocalizationResult
	{
		/// <summary>Null unless <see cref="VisualLocalizer.KeepSolveInputs"/> is set.</summary>
		public SolveInputs inputs;
		public GravityPnPResult pose;
		public int keyframesMatched;
		public int bestMutual;
		/// <summary>The node the matched landmarks are anchored to (those of other nodes too far from it in drift are left out).</summary>
		public ulong anchorNode;
		/// <summary>The map points of the ranged inliers (within 30 m), where the map has them: what the solve stood on.</summary>
		public Vector3[] inlierPoints;
		public string failure;
		/// <summary>Query frames the solve stood on.</summary>
		public int frames;
		/// <summary>Inliers of the query's own frame: fewer than the pose's when earlier frames were solved with it.</summary>
		public int frameInliers;

		public bool Success => pose.success;

		public override string ToString() => pose.success
			? $"{pose} keyframes={keyframesMatched} mutual={bestMutual}{(frames > 1 ? $" frames={frames} ({frameInliers} inliers in the latest)" : "")}"
			: $"failed: {failure ?? pose.failure} keyframes={keyframesMatched} mutual={bestMutual} correspondences={pose.correspondences}";
	}
}
