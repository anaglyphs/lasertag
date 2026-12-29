using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.XR.ARFoundation;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>
	/// Visual relocalization against a map of tracked landmarks.
	///
	/// Mapping is <see cref="VisualMapper"/>'s, and the camera and networks are
	/// <see cref="InferenceQueue"/>'s.
	///
	/// Localizing: a query frame retrieves the keyframes
	/// that share the most features, matches them, and solves the gravity-aligned pose
	/// from the landmarks those matches sight, keeping only landmarks whose nodes agree
	/// with each other in drift. Far landmarks pin yaw, ranged ones translation, and the
	/// result carries both uncertainties for the caller to gate on.
	/// </summary>
	public class VisualLocalizer : MonoBehaviour
	{
		public static VisualLocalizer Instance { get; private set; }

		/// <summary>Every result carries what its solve stood on (<see cref="SolveInputs"/>): for tests that know the truth.</summary>
		public static bool KeepSolveInputs;

		/// <summary>When set before the localizer wakes, overrides freezeEstablishedLandmarks: for A/B tests.</summary>
		public static bool? FreezeOverride;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => KeepSolveInputs = false;

		[SerializeField] private VisualMapper.Settings mapperSettings = new();
		[SerializeField] private InferenceQueue.Settings inferenceSettings = new();

		private const int EnoughCorrespondences = 50, MinSightingsWhenSearching = 20;

		[Header("Localization")]
		[Tooltip("Views LighterGlue matches a query against, best shared features first")]
		[SerializeField] private int keyframesPerQuery = 2;
		[SerializeField] private int minMutual = 12;
		[SerializeField] private GravityPnP.Settings pnp = GravityPnP.Settings.Default;

		[Header("Diagnosis")]
		[Tooltip("Keep the frames behind the map (and recent ones besides) for AlignmentDiagnosis to save. Editor and development builds only")]
		[SerializeField] private bool recordFrames = true;
		[Tooltip("Frames kept besides those of keyframes still in the map")]
		[SerializeField] private int recentFrames = 96;

		public bool Urgent
		{
			get => queue.Aligning;
			set => queue.Aligning = value;
		}

		public bool Probing
		{
			get => queue.Probing;
			set => queue.Probing = value;
		}

		/// <summary>The pose graph keyframes are anchored to; no mapping without one.</summary>
		public IKeyframeAnchoring Anchoring
		{
			get => Map.Anchoring;
			set => Map.Anchoring = value;
		}

		/// <summary>The device's depth sensor, for ranging new views' features; null to range by triangulation alone.</summary>
		public IFeatureRangeSensor RangeSensor { get; set; }

		public VisualMap Map { get; private set; }
		internal int TrackingGeneration { get; private set; }

		public void InvalidateTracking()
		{
			TrackingGeneration++;
			queue.ForgetImage();
		}

		/// <summary>The frames behind the map and recent queries, with what became of each.</summary>
		public VisualFrameLog Frames { get; } = new();
		public bool IsAvailable => queue.IsAvailable;
		/// <inheritdoc cref="InferenceQueue.CameraDelivers"/>
		public bool CameraDelivers => queue.CameraDelivers;
		public bool CameraStalled => queue.CameraStalled;
		public bool LastFrameBlurred => queue.LastFrameBlurred;

		public bool TrackingReady
		{
			get => queue.TrackingReady;
			set => queue.TrackingReady = value;
		}
		/// <summary>Feature localization noise, pixels: what a sighting's angular sigma is made of.</summary>
		public float PixelSigma => pnp.pixelSigma;

		/// <summary>What became of mapping attempts since the start (or since a test reset them).</summary>
		public VisualMapper.Counts Mapping
		{
			get => mapper.Mapping;
			set => mapper.Mapping = value;
		}

		/// <summary>A keyframe is being tried, or a query holds the extractor mapping would need.</summary>
		public bool IsMappingOrExtracting => mapper.IsBusy || queue.ExtractorBusy;

		internal bool CanReadBackgroundFrame => isActiveAndEnabled && queue.CanStartMapping;

		/// <inheritdoc cref="InferenceQueue.HoldCapture"/>
		public bool HoldCapture
		{
			get => queue.HoldCapture;
			set
			{
				queue.HoldCapture = value;
				if (value) queue.ForgetImage();
			}
		}

		public VisualMapQuality Quality => Map.Quality(pnp.rangedFraction);

		private InferenceQueue queue;
		private VisualMapper mapper;

		public event Action<VisualKeyframe> KeyframeAdded = delegate { };
		/// <summary>A new view with its features, before its tracks are built over the next frames and it joins the map: all a measurement of it needs.</summary>
		public event Action<VisualKeyframe> KeyframeExtracted = delegate { };
		internal void RaiseKeyframeExtracted(VisualKeyframe keyframe) => KeyframeExtracted.Invoke(keyframe);
		internal void RaiseKeyframeAdded(VisualKeyframe keyframe) => KeyframeAdded.Invoke(keyframe);

		/// <summary>
		/// Every feature of each query frame matched against the map, solved or not, marking those
		/// the map recognized, with the frame's camera in the world as it stands now.
		/// </summary>
		public event Action<Pose, SeenFeature[]> FeaturesSeen = delegate { };

		private const float MinRangedInverseDepth = 1f / 30f, MaxRangedInverseDepthSigmaShare = 0.5f;

		private static readonly List<Correspondence> NothingRecognized = new();

		/// <summary>Reports a captured frame's features as seen, none recognized, for a query used without the map.</summary>
		public void ReportFeaturesSeen(VisualQuery query) => RaiseFeaturesSeen(query, NothingRecognized);

		private void RaiseFeaturesSeen(VisualQuery query, List<Correspondence> correspondences)
		{
			Transform trackingSpace = MainXRRig.TrackingSpace;
			FeatureSet features = query.features;
			if (trackingSpace == null || features == null || features.Count == 0) return;

			// the query's own distance is unknown: the landmark's from where it was first seen stands in
			Dictionary<float2, float> recognizedRangeByPixel = new();
			foreach (Correspondence c in correspondences)
			{
				if (c.camera != 0) continue;
				bool ranged = c.inverseDepth > MinRangedInverseDepth && c.inverseDepthSigma < MaxRangedInverseDepthSigmaShare * c.inverseDepth;
				recognizedRangeByPixel[c.pixel] = ranged ? 1f / c.inverseDepth : 0;
			}

			SeenFeature[] seen = new SeenFeature[features.Count];
			for (int i = 0; i < features.Count; i++)
			{
				float2 pixel = features.keypoints[i];
				bool recognized = recognizedRangeByPixel.TryGetValue(pixel, out float range);
				seen[i] = new SeenFeature { ray = query.intrinsics.Ray(pixel), range = range, recognized = recognized };
			}

			Pose camera = new(trackingSpace.TransformPoint(query.cameraInTrackingSpace.position), trackingSpace.rotation * query.cameraInTrackingSpace.rotation);
			FeaturesSeen.Invoke(camera, seen);
		}

		internal int MinMutual => minMutual;

		private void Awake()
		{
			Instance = this;
			Map = new VisualMap(mapperSettings.mapCapacity)
			{
				coverageCell = mapperSettings.coverageCell, coverageHeadings = mapperSettings.coverageHeadings,
				freezeEstablished = FreezeOverride ?? mapperSettings.freezeEstablishedLandmarks,
				// diagnostics in development builds still read them
				dropEstablishedSightings = !Debug.isDebugBuild,
				refineEstablished = mapperSettings.refineEstablishedLandmarks,
			};
			queue = new InferenceQueue(this, inferenceSettings);
			mapper = new VisualMapper(this, mapperSettings, queue);
			// release builds keep no frames: every keyframe's image would stay on the managed heap
			Frames.enabled = recordFrames && Debug.isDebugBuild;
			Frames.capacity = recentFrames;
			Map.Evicted += k => Frames.Pin(k.frame, false);
			Map.Cleared += Frames.UnpinAll;
		}

		private void Start()
		{
			ARCameraManager cameraManager = FindFirstObjectByType<ARCameraManager>();
			if (cameraManager == null || MainXRRig.Instance == null)
			{
				Debug.Log($"[{nameof(VisualLocalizer)}] no AR camera: visual localization unavailable");
				enabled = false;
				return;
			}

			if (!queue.TryStart(cameraManager)) enabled = false;
		}

		private void OnDestroy()
		{
			queue?.Dispose();
			Map?.Dispose();
			if (Instance == this) Instance = null;
		}

		/// <summary>No view becomes a keyframe while this is set: where this headset is isn't known well enough to place one.</summary>
		public bool MappingPaused { get; set; }

		private void Update()
		{
			if (!MappingPaused) mapper.Tick();
		}

		// ---- querying ----------------------------------------------------------

		/// <summary>
		/// Captures and describes the current frame for localization, here or on another
		/// headset. Null when no frame is available or the head is turning too fast.
		/// </summary>
		public async Awaitable<VisualQuery> CaptureQueryAsync()
		{
			int generation = TrackingGeneration;
			if (!TrackingReady || !queue.IsAvailable || !await queue.AcquireExtractor()) return null;
			try
			{
				CapturedImage image = queue.Image;
				if (generation != TrackingGeneration || !await CapturePixelsAsync(image, mapperSettings.maxAngularSpeed, default)) return null;
				VisualQuery query = new()
				{
					intrinsics = image.intrinsics,
					camera = image.cameraInWorld,
					cameraInTrackingSpace = image.cameraInTrackingSpace,
					trackingSpace = image.trackingSpace,
					timestampNs = image.timestampNs,
				};

				if (Anchoring != null && Anchoring.TryAnchor(image.cameraInTrackingSpace, out ulong node, out Pose cameraInNode))
				{
					query.node = node;
					query.cameraInNode = cameraInNode;
				}

				VisualFrameRecord record = Frames.Begin("query", image, query.node, query.cameraInNode);
				query.frame = record?.sequence ?? 0;
				query.features = await queue.ExtractAsync(image.pixels, image.content);
				if (record != null) record.features = query.features;
				return generation == TrackingGeneration && TrackingReady && query.features != null ? query : null;
			}
			finally
			{
				queue.ReleaseExtractor();
			}
		}

		/// <summary>
		/// Takes the current camera frame and hands it to <paramref name="read"/>, which copies
		/// what it keeps: the buffer is reused. False when no frame is available or the head
		/// turns faster than <paramref name="maxAngularSpeed"/> (°/s).
		/// </summary>
		public async Awaitable<bool> ReadFrameAsync(float maxAngularSpeed, Action<CapturedImage> read)
		{
			if (!queue.IsAvailable || !await queue.AcquireExtractor()) return false;
			try
			{
				if (!queue.TryCapture(maxAngularSpeed)) return false;
				read(queue.Image);
				return true;
			}
			finally
			{
				queue.ReleaseExtractor();
			}
		}

		internal async Awaitable<bool> ReadFrameAsync(CapturedImage into, float maxAngularSpeed, float earliest,
			Func<CapturedImage, Awaitable<bool>> reuse, CancellationToken cancellation)
		{
			if (!CanReadBackgroundFrame || !AppFocus.IsFocused || !await queue.AcquireExtractor()) return false;
			try
			{
				if (queue.ImageTime >= earliest && queue.Image.angularSpeed <= maxAngularSpeed && await reuse(queue.Image))
					return !queue.Urgent && !queue.HoldCapture && AppFocus.IsFocused;

				return await CapturePixelsAsync(into, maxAngularSpeed, cancellation) && !queue.Urgent;
			}
			finally
			{
				queue.ReleaseExtractor();
			}
		}

		private async Awaitable<bool> CapturePixelsAsync(CapturedImage into, float maxAngularSpeed, CancellationToken cancellation)
		{
			int generation = TrackingGeneration;
			if (queue.AcquireFrame(into, maxAngularSpeed, out PassthroughCapture.Exposure exposure) != FrameAcquisition.Captured) return false;
			using (exposure)
				if (!queue.TrySchedulePixels(exposure, into)) return false;

			await queue.FinishPixelsAsync(cancellation);
			return this && isActiveAndEnabled && generation == TrackingGeneration && TrackingReady && queue.IsAvailable && !queue.HoldCapture && AppFocus.IsFocused;
		}

		// what a query's features were matched to, before the solve
		private sealed class Matching
		{
			public readonly List<Correspondence> correspondences = new();
			public int keyframesMatched, bestMutual;
			public string failure;
		}

		/// <summary>
		/// Where the query camera is in this map's frame, as the gravity-aligned transform
		/// from the query's world (the pose in <see cref="VisualQuery.camera"/>) to the map's.
		/// </summary>
		public async Awaitable<VisualLocalizationResult> LocalizeAsync(VisualQuery query, LocalizeOptions options = default)
		{
			using AndroidTrace.Latency latency = new("VisualLocalizer.Localize latency");
			VisualLocalizationResult result = default;
			if (!queue.IsAvailable || query?.features == null || Anchoring == null)
			{
				result.failure = "unavailable";
				return result;
			}

			int generation = Map.Generation;
			int tracking = TrackingGeneration;
			IKeyframeAnchoring anchoring = Anchoring;
			bool Current() => this && Map.Generation == generation && TrackingGeneration == tracking && Anchoring == anchoring;

			if (!await queue.AcquireMatcher())
			{
				result.failure = "destroyed";
				return result;
			}

			try
			{
				if (!Current()) return new VisualLocalizationResult { failure = "frame changed" };
				Map.RefreshPlacement();

				Matching matching = await Match(query, options, anchoring, Current);
				if (!Current()) return new VisualLocalizationResult { failure = "frame changed" };

				result.keyframesMatched = matching.keyframesMatched;
				result.bestMutual = matching.bestMutual;
				RaiseFeaturesSeen(query, matching.correspondences);
				if (!Current()) return new VisualLocalizationResult { failure = "frame changed" };
				if (matching.failure != null)
				{
					result.failure = matching.failure;
					return result;
				}

				Pose[] cameras = { query.camera };
				PinholeCamera[] calibration = null;
				List<Correspondence> matched = matching.correspondences;
				if (options.pool != null)
				{
					options.pool.Prepare(generation, tracking);
					(cameras, matched) = options.pool.With(query, matching.correspondences, out calibration);
					options.pool.Add(query, matching.correspondences);
				}

				List<Correspondence> correspondences = Consistent(matched, anchoring, out result.anchorNode);
				GravityPnP.Settings settings = pnp;
				// RANSAC and Gauss-Newton over a few hundred correspondences: pure math, on a worker
				PinholeCamera intrinsics = query.intrinsics;
				int seed = (int)(query.timestampNs & 0x7fffffff);
				int views = matching.keyframesMatched;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					using AndroidTrace trace = new("VisualLocalizer.GravityPnP");
					result.pose = GravityPnP.Solve(correspondences, intrinsics, cameras, settings, seed, calibration);
					// plus the matched views' own placement error, which all their landmarks share
					GravityPnP.AddViewUncertainty(ref result.pose, settings, views);
					GravityPnP.AddDepthScaleUncertainty(ref result.pose, correspondences, settings);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}
				if (!Current()) return new VisualLocalizationResult { failure = "frame changed" };
				result.frames = cameras.Length;
				if (KeepSolveInputs)
					result.inputs = new SolveInputs { correspondences = correspondences, cameras = cameras, intrinsics = intrinsics, calibration = calibration, settings = settings, trackingSpace = query.trackingSpace };
				if (result.pose.success && result.pose.inlierIndices != null)
				{
					List<Vector3> points = new(result.pose.inlierIndices.Length);
					foreach (int i in result.pose.inlierIndices)
					{
						if (correspondences[i].camera == 0) result.frameInliers++;
						if (correspondences[i].inverseDepth > 1f / 30f) points.Add(correspondences[i].Point);
					}

					result.inlierPoints = points.ToArray();
				}

				Frames.Note(query.frame, $"localized{(cameras.Length > 1 ? $" ({cameras.Length} frames)" : "")}: {result} anchor={result.anchorNode:X16}");
				return result;
			}
			catch (Exception e)
			{
				Debug.LogException(e, this);
				result.failure = e.Message;
				return result;
			}
			finally
			{
				queue.ReleaseMatcher();
			}
		}

		/// <summary>
		/// LighterGlue against the views retrieval ranks as sharing the most features with the
		/// query: the whole view against the whole view.
		/// </summary>
		private async Awaitable<Matching> Match(VisualQuery query, LocalizeOptions options, IKeyframeAnchoring anchoring, Func<bool> current)
		{
			Matching m = new();
			bool urgent = options.urgent || queue.Urgent;
			Func<VisualKeyframe, bool> filter = options.skipOwnViews ? k => k.owner != Map.LocalOwner : null;
			List<(VisualKeyframe keyframe, int mutual)> candidates = await Map.RetrieveAsync(query.features, options.maxViews > 0 ? VisualMap.MaxRetrievalCandidates : keyframesPerQuery, minMutual, filter,
				candidatesPerFrame: queue.RetrievalCandidatesPerFrame(urgent), current: current);
			if (!current()) return m;
			if (candidates.Count == 0)
			{
				m.failure = $"no keyframe shares {minMutual} features ({Quality})";
				return m;
			}

			m.bestMutual = candidates[0].mutual;

			object queryToken = new();
			List<(int feature, int landmark, float confidence, int order)> choices = new();
			HashSet<int> usedFeatures = new(), usedLandmarks = new();
			List<int> sighting = new();
			foreach ((VisualKeyframe keyframe, int _) in candidates)
			{
				if (options.maxViews > 0 && (m.keyframesMatched >= options.maxViews || m.correspondences.Count >= EnoughCorrespondences)) break;

				// only the keyframe's features that sight a usable landmark can become
				// correspondences: the rest would only take the matcher's time and slots
				if (!Map.Holds(keyframe)) continue;
				sighting.Clear();
				for (int j = 0; j < keyframe.features.Count; j++)
					if (Map.TryGetLandmark(keyframe.landmarks[j], out Landmark l) && l.IsUsable) sighting.Add(j);
				if (sighting.Count < (options.maxViews > 0 ? MinSightingsWhenSearching : 6)) continue;

				(int[] matches, float[] confidence) = await queue.MatchAsync(query.features, keyframe.features, sighting, urgent, queryToken);
				if (!current()) return m;
				if (matches == null || !Map.Holds(keyframe)) continue;
				using AndroidTrace trace = new("VisualLocalizer.Correspondences");
				m.keyframesMatched++;

				for (int i = 0; i < matches.Length; i++)
				{
					if (matches[i] < 0) continue;
					int j = sighting[matches[i]];
					choices.Add((i, keyframe.landmarks[j], confidence[i], choices.Count));
				}

				// A stronger match can displace two weaker pairs and free their other endpoints.
				choices.Sort(static (a, b) =>
				{
					int byConfidence = b.confidence.CompareTo(a.confidence);
					return byConfidence != 0 ? byConfidence : a.order.CompareTo(b.order);
				});
				usedFeatures.Clear();
				usedLandmarks.Clear();
				m.correspondences.Clear();
				foreach ((int feature, int id, float score, int _) in choices)
				{
					if (usedFeatures.Contains(feature) || usedLandmarks.Contains(id)) continue;
					if (!Map.TryGetLandmark(id, out Landmark landmark) || !landmark.IsUsable) continue;
					if (!landmark.TryPlace(anchoring, out float3 origin, out float3 direction)) continue;
					usedFeatures.Add(feature);
					usedLandmarks.Add(id);
					float2 pixel = query.features.keypoints[feature];
					Correspondence c = new()
					{
						pixel = pixel,
						ray = query.intrinsics.Ray(pixel),
						origin = origin,
						direction = direction,
						inverseDepth = landmark.inverseDepth,
						inverseDepthSigma = landmark.inverseDepthSigma,
						confidence = score,
						node = landmark.node,
						landmark = landmark.id + 1,
					};

					m.correspondences.Add(c);
				}
			}

			if (m.keyframesMatched == 0) m.failure = $"the {candidates.Count} nearest views sight too few landmarks";
			return m;
		}

		/// <inheritdoc cref="VisualMapExport.ExportAsync"/>
		public Awaitable ExportAsync(string folder) => VisualMapExport.ExportAsync(Map, Quality, Frames, JsonUtility.ToJson(this, true), folder);

		/// <summary>
		/// The correspondences whose landmarks hang together: anchored to the node most of
		/// them are, or to nodes within the trust window of it. Landmarks from either side
		/// of a loop not yet closed sit a drift apart; one rigid fit can match only one side.
		/// </summary>
		private List<Correspondence> Consistent(List<Correspondence> correspondences, IKeyframeAnchoring anchoring, out ulong anchor)
		{
			using AndroidTrace trace = new("VisualLocalizer.Consistent");
			Dictionary<ulong, int> votes = new();
			foreach (Correspondence c in correspondences)
			{
				votes.TryGetValue(c.node, out int v);
				votes[c.node] = v + 1;
			}

			anchor = 0;
			int best = 0;
			foreach ((ulong node, int v) in votes)
				if (v > best)
				{
					best = v;
					anchor = node;
				}

			ulong a = anchor;
			return correspondences.FindAll(c => c.node == a || anchoring.Drift(a, c.node) <= mapperSettings.trustDrift);
		}
	}
}
