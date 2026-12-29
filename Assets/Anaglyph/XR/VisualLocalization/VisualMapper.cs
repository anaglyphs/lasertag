using System;
using System.Collections.Generic;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>
	/// Whenever the pose graph tracks the headset, new views of the passthrough camera become
	/// keyframes anchored to the current node. Each is matched to the keyframes near it whose
	/// nodes are within the drift window, consecutive views of one stretch of tracking, and the
	/// matches extend landmark tracks, whose inverse depth is triangulated from the sightings.
	/// Views from across a longer walk are never triangulated together: that is what a loop
	/// closure is for.
	/// </summary>
	public sealed class VisualMapper
	{
		[Serializable]
		public sealed class Settings
		{
			[Header("Mapping")]
			[Tooltip("Seconds after a keyframe before the next is tried")]
			public float mappingInterval = 0.5f;
			[Tooltip("Seconds before retrying a missing or blurred background camera frame")]
			public float mappingRetry = 0.02f;
			[Tooltip("A head turning slower than this (°/s) is still enough to capture at once; between it and the blur limit, capture waits while the turn is still slowing quickly, for the stillest frame of the settle")]
			public float calmAngularSpeed = 15f;
			[Tooltip("Seconds before looking again when the view is nothing new: standing still, no image is converted every frame only to be dropped")]
			public float notNovelRetry = 0.1f;
			[Tooltip("Seconds before trying again after a frame with too few features to be a keyframe: a blank wall or a dark room stays new to the map, and would be extracted again at once")]
			public float fewFeaturesRetry = 0.5f;
			public float keyframeMinDistance = 0.5f;
			public float keyframeMinAngle = 20f;
			[Tooltip("Head rotation above this (°/s) blurs the passthrough image too much to map or query")]
			public float maxAngularSpeed = 40f;
			public int minKeyframeFeatures = 100;
			public int mapCapacity = 256;
			[Tooltip("When the map is full, keyframes are given up from the most crowded bucket of place and heading, so every place and direction keeps a view. Cell side at the finest level, meters")]
			public float coverageCell = 1f;
			[Tooltip("Heading bins at the finest level; each coarsening halves them and doubles the cell")]
			public int coverageHeadings = 8;

			[Header("Tracks")]
			[Tooltip("A landmark triangulated from the views that founded it only takes in later views as Refine Established Landmarks allows")]
			public bool freezeEstablishedLandmarks = true;
			[Tooltip("An established landmark goes on being refitted from later views of the same walk, through raw tracking alone: a far point needs a long baseline, and no map or solve goes into it")]
			public bool refineEstablishedLandmarks = true;
			[Tooltip("Expected drift (m) from where a landmark was first seen up to which later views refine it: 0.077 is about 30 m of walk")]
			public float refineWalkDrift = 0.077f;
			[Tooltip("A view refines a landmark only this far (m) from the last view that did: closer adds little baseline")]
			public float refineMinBaseline = 1.5f;
			[Tooltip("Sightings a landmark's fit holds at most")]
			public int refineMaxViews = 12;
			[Tooltip("A landmark is established once its depth sigma is within this fraction of its depth...")]
			public float establishedDepthSigma = 0.1f;
			[Tooltip("...or once this many views have sighted it, whichever comes first")]
			public int establishedViews = 6;
			[Tooltip("Views a landmark must have survived before it's established: two always agree along their epipolar line, so a mismatched track takes a third view to show")]
			public int establishedMinViews = 3;
			[Tooltip("Expected drift (m) between two keyframes' nodes up to which their views are triangulated together; beyond it they can only be loop-closed")]
			public float trustDrift = 0.031f;
			public int trackNeighbors = 3;
			[Tooltip("Features matched against a neighbor per frame: spreading it keeps one job from holding up the frame")]
			public int trackRowsPerFrame = MutualNearestMatcher.DefaultRowsPerFrame;
			public float neighborDistance = 4f;
			[Tooltip("Lowest descriptor cosine a mutual nearest neighbor match may have")]
			public float trackMinCosine = 0.82f;
		}

		/// <summary>What became of mapping attempts since the start (or since a test reset them).</summary>
		public struct Counts
		{
			public int attempts, noFrame, noPose, blurred, notNovel, fewFeatures, stale, added;
			public float extractSeconds, busySeconds;
			public override string ToString() =>
				$"{added} keyframes of {attempts} attempts: {blurred} blurred, {notNovel} nothing new, {noFrame} no frame, {noPose} no pose, {fewFeatures} too few features, {stale} map changed; {(added > 0 ? extractSeconds / added : 0):F2} s extracting and {(added > 0 ? busySeconds / added : 0):F2} s in all per keyframe";
		}

		public Counts Mapping;

		private readonly VisualLocalizer owner;
		private readonly Settings settings;
		private readonly InferenceQueue queue;
		private float nextMapping;
		// one keyframe at a time from capture until it is in the map. The extractor is let go
		// once its features are out: matching them into the map takes up to a second more, which
		// a query's capture shouldn't wait behind
		private bool mappingBusy;
		private Observation[] fitSightings = Array.Empty<Observation>();

		/// <summary>A keyframe is being tried: its frame is taken and not yet settled into the map.</summary>
		public bool IsBusy => mappingBusy;

		// the head's turn rate, frame to frame, for priming captures on the moment it settles
		private Quaternion lastHeadRotation;
		private bool hasHeadRotation;
		private float turnRate, previousTurnRate;

		private static readonly ProfilerMarker SnapshotMarker = new("VisualLocalizer.NodePoseSnapshot");

		// established landmarks still within reach of being refined
		private readonly List<Landmark> refining = new();

		public VisualMapper(VisualLocalizer owner, Settings settings, InferenceQueue queue)
		{
			this.owner = owner;
			this.settings = settings;
			this.queue = queue;
			Map.Cleared += refining.Clear;
		}

		private VisualMap Map => owner.Map;
		private VisualFrameLog Frames => owner.Frames;
		private IKeyframeAnchoring Anchoring => owner.Anchoring;

		// the head where the graph has it now, against the trusted keyframes' last placement:
		// a cheap stand-in for the capture's own check, which still decides
		private bool LooksNovel()
		{
			using AndroidTrace trace = new("VisualMapper.LooksNovel");
			IKeyframeAnchoring anchoring = Anchoring;
			if (anchoring == null || MainXRRig.Instance == null) return false;
			Transform head = MainXRRig.Camera.transform, space = MainXRRig.TrackingSpace;
			Pose inTrackingSpace = new(space.InverseTransformPoint(head.position), Quaternion.Inverse(space.rotation) * head.rotation);
			if (!anchoring.TryAnchor(inTrackingSpace, out ulong node, out Pose cameraInNode)) return false;
			if (!Landmark.TryCamera(anchoring, node, cameraInNode, out Pose camera)) return false;
			return Map.IsNovel(camera, node, settings.trustDrift, settings.keyframeMinDistance, settings.keyframeMinAngle);
		}

		private void TrackTurnRate()
		{
			if (MainXRRig.Instance == null) return;
			Quaternion rotation = MainXRRig.Camera.transform.localRotation;
			previousTurnRate = turnRate;
			turnRate = hasHeadRotation && Time.unscaledDeltaTime > 0 ? Quaternion.Angle(lastHeadRotation, rotation) / Time.unscaledDeltaTime : float.PositiveInfinity;
			lastHeadRotation = rotation;
			hasHeadRotation = true;
		}

		public void Tick()
		{
			TrackTurnRate();
			if (mappingBusy || Time.unscaledTime < nextMapping || Anchoring == null || !queue.CanStartMapping) return;

			// While a turn is still slowing quickly the next frame is the sharper one.
			if (turnRate > settings.maxAngularSpeed) return;
			if (turnRate > settings.calmAngularSpeed && turnRate < previousTurnRate * 0.8f) return;

			// nothing new in view (standing, or retracing a step): decided from the head pose,
			// before an image is acquired and converted on this thread
			if (!LooksNovel())
			{
				nextMapping = Time.unscaledTime + settings.notNovelRetry;
				return;
			}

			nextMapping = Time.unscaledTime + settings.mappingRetry;
			TryAddKeyframeAsync().RunUntilCancelled();
		}

		private async Awaitable TryAddKeyframeAsync()
		{
			float attemptStart = Time.realtimeSinceStartup;
			if (!await queue.AcquireExtractor()) return;
			using AndroidTrace.Latency latency = new("VisualMapper.AddKeyframe latency");
			CapturedImage image = queue.Image;
			mappingBusy = true;
			bool extracting = true;
			try
			{
				Mapping.attempts++;
				FrameAcquisition result = queue.AcquireFrame(image, settings.maxAngularSpeed, out PassthroughCapture.Exposure exposure);
				if (result != FrameAcquisition.Captured)
				{
					using AndroidTrace rejected = new(result switch
					{
						FrameAcquisition.Blurred => "VisualMapper.Blurred",
						FrameAcquisition.NoPose => "VisualMapper.NoPose",
						_ => "VisualMapper.NoFrame"
					});
					if (result == FrameAcquisition.Blurred) Mapping.blurred++;
					else if (result == FrameAcquisition.NoPose) Mapping.noPose++;
					else Mapping.noFrame++;
					return;
				}

				IKeyframeAnchoring anchoring = Anchoring;
				ulong node;
				Pose cameraInNode;
				bool original;
				using (exposure)
				{
					// The lens pose at exposure can differ from the live head pose that triggered the attempt.
					if (anchoring == null || !anchoring.TryAnchor(image.cameraInTrackingSpace, out node, out cameraInNode) ||
					    !Landmark.TryCamera(anchoring, node, cameraInNode, out Pose camera))
					{
						using AndroidTrace rejected = new("VisualMapper.NoPose");
						Mapping.noPose++;
						return;
					}

					Map.RefreshPlacement();
					if (!Map.IsNovel(camera, node, settings.trustDrift, settings.keyframeMinDistance, settings.keyframeMinAngle, out original))
					{
						using AndroidTrace rejected = new("VisualMapper.NotNovel");
						Mapping.notNovel++;
						nextMapping = Time.unscaledTime + settings.notNovelRetry;
						return;
					}

					if (!queue.TrySchedulePixels(exposure, image))
					{
						using AndroidTrace rejected = new("VisualMapper.NoPixels");
						Mapping.noFrame++;
						return;
					}
				}

				int mapGeneration = Map.Generation;
				int trackingGeneration = owner.TrackingGeneration;
				bool Current() => owner && owner.isActiveAndEnabled && queue.IsAvailable && !owner.MappingPaused &&
					!queue.HoldCapture && AppFocus.IsFocused && Map.Generation == mapGeneration &&
					owner.TrackingGeneration == trackingGeneration && Anchoring == anchoring;

				IFeatureRangeSensor sensor = owner.RangeSensor;
				long depthTimestampNs = 0;
				try
				{
					if (sensor != null && !sensor.TryCapture(out depthTimestampNs)) sensor = null;
				}
				catch (Exception e)
				{
					Debug.LogException(e, owner);
					sensor = null;
				}

				await queue.FinishPixelsAsync(owner.destroyCancellationToken);
				if (!Current())
				{
					Mapping.stale++;
					return;
				}

				// everything about the frame is read now: the image buffer is reused
				PinholeCamera intrinsics = image.intrinsics;
				Pose cameraInTrackingSpace = image.cameraInTrackingSpace;
				long timestampNs = image.timestampNs;
				VisualFrameRecord record = Frames.Begin("map", image, node, cameraInNode);
				if (record != null && sensor != null) record.depthTimestampNs = depthTimestampNs;
				int frame = record?.sequence ?? 0;

				float extractStart = Time.realtimeSinceStartup;
				FeatureSet features = await queue.ExtractMappingAsync(image.pixels, image.content);
				Mapping.extractSeconds += Time.realtimeSinceStartup - extractStart;
				queue.ReleaseExtractor();
				extracting = false;
				if (record != null) record.features = features;
				if (features == null || !Current())
				{
					Mapping.stale++;
					return;
				}
				if (features.Count < settings.minKeyframeFeatures)
				{
					using AndroidTrace rejected = new("VisualMapper.FewFeatures");
					Mapping.fewFeatures++;
					Frames.Note(frame, $"not a keyframe: {features.Count} features < {settings.minKeyframeFeatures}");
					nextMapping = Time.unscaledTime + settings.fewFeaturesRetry;
					return;
				}

				SensedRange[] sensedRanges = await SenseRanges(sensor, cameraInTrackingSpace, intrinsics, features);
				if (!Current())
				{
					Mapping.stale++;
					Frames.Note(frame, "not a keyframe: the map or anchoring changed while extracting");
					return;
				}

				VisualKeyframe keyframe = new()
				{
					features = features,
					intrinsics = intrinsics,
					node = node,
					cameraInNode = cameraInNode,
					landmarks = new int[features.Count],
					sensedRanges = sensedRanges,
					timestampNs = timestampNs,
					frame = frame,
					original = original,
					owner = Map.LocalOwner,
				};
				Array.Fill(keyframe.landmarks, -1);

				// the node may have moved in a solve meanwhile
				if (!Landmark.TryCamera(anchoring, node, cameraInNode, out keyframe.camera)) return;

				owner.RaiseKeyframeExtracted(keyframe);
				await ExtendTracks(keyframe, mapGeneration, Current);
			}
			catch (Exception e) when (e is not OperationCanceledException)
			{
				Debug.LogException(e, owner);
			}
			finally
			{
				if (extracting) queue.ReleaseExtractor();
				mappingBusy = false;
				Mapping.busySeconds += Time.realtimeSinceStartup - attemptStart;
			}
		}

		private async Awaitable<SensedRange[]> SenseRanges(IFeatureRangeSensor sensor, Pose cameraInTrackingSpace,
			PinholeCamera intrinsics, FeatureSet features)
		{
			if (sensor == null || sensor != owner.RangeSensor) return null;
			float3[] rays = new float3[features.Count];
			for (int i = 0; i < rays.Length; i++) rays[i] = intrinsics.Ray(features.keypoints[i]);
			try
			{
				return await sensor.SenseAsync(cameraInTrackingSpace, rays);
			}
			catch (Exception e)
			{
				Debug.LogException(e, owner);
				return null;
			}
		}

		/// <summary>
		/// Matches the new keyframe against trusted neighbors: a match to a feature that
		/// already sights a landmark extends its track, a match to one that doesn't starts a
		/// track there. Then every touched landmark is re-triangulated.
		/// </summary>
		private async Awaitable ExtendTracks(VisualKeyframe keyframe, int mapGeneration, Func<bool> current)
		{
			List<(VisualKeyframe keyframe, int mutual)> neighbors = await Map.RetrieveAsync(keyframe.features, settings.trackNeighbors, owner.MinMutual,
				k => Map.IsTrusted(k, keyframe.node, settings.trustDrift), keyframe.camera, settings.neighborDistance, candidatesPerFrame: queue.RetrievalCandidatesPerFrame(queue.Urgent),
				scoreOnlyToChoose: true, current: current);
			if (!current()) return;

			// the views that share enough with it, those that share the most first: a feature takes the first track it matches
			List<(VisualKeyframe neighbor, int[] matches, int mutual)> matched = new(neighbors.Count);
			int maxFeatures = 0;
			foreach ((VisualKeyframe neighbor, int _) in neighbors)
				maxFeatures = math.max(maxFeatures, neighbor.features.Count);
			if (maxFeatures > 0)
			{
				using MutualNearestMatcher.Query query = new(keyframe.features, maxFeatures);
				foreach ((VisualKeyframe neighbor, int _) in neighbors)
				{
					if (!Map.Holds(neighbor)) continue;
					bool StillNeeded() => current() && Map.Holds(neighbor);
					(int[] matches, _) = await query.MatchAsync(neighbor.features, settings.trackMinCosine,
						settings.trackRowsPerFrame, includeConfidence: false, current: StillNeeded);
					if (!current()) return;
					if (matches == null) continue;
					int mutual = 0;
					foreach (int match in matches)
						if (match >= 0) mutual++;
					if (mutual >= owner.MinMutual) matched.Add((neighbor, matches, mutual));
				}
			}

			matched.Sort((a, b) => b.mutual.CompareTo(a.mutual));

			// why no neighbor: none near, or none near and trusted (a glance's view shares too little with them)
			string lonely = null;
#if DEBUG
			if (matched.Count == 0)
			{
				int near = 0, trusted = 0;
				foreach (VisualKeyframe k in Map.Keyframes)
				{
					if (k == keyframe || Vector3.Distance(k.camera.position, keyframe.camera.position) > settings.neighborDistance) continue;
					near++;
					if (Map.IsTrusted(k, keyframe.node, settings.trustDrift)) trusted++;
				}

				lonely = $" (alone: {near} near, {trusted} trusted)";
			}
#endif

			// the anchoring's graph may have been cleared while matching
			if (Map.Anchoring == null || !Map.Anchoring.TryGetNodeWorld(keyframe.node, out _))
			{
				Frames.Note(keyframe.frame, "not a keyframe: its node left the graph while matching");
				return;
			}

			Map.Add(keyframe);
			Frames.Pin(keyframe.frame, true);
			HashSet<Landmark> touched = new();
			int extended = 0, started = 0, sighted = 0, sensed = 0;
			using (new AndroidTrace("VisualMapper.LinkLandmarks"))
			{
				foreach ((VisualKeyframe neighbor, int[] matches, int _) in matched)
				{
					// evicted while matching, or to make room for this view: a track started there would never be released
					if (!Map.Holds(neighbor)) continue;
					for (int i = 0; i < matches.Length; i++)
					{
						int j = matches[i];
						if (j < 0) continue;
						if (!Map.TryGetLandmark(neighbor.landmarks[j], out Landmark landmark))
						{
							// the point another neighbor already gave this view: the neighbor's sighting joins it
							if (Map.TryGetLandmark(keyframe.landmarks[i], out Landmark held))
							{
								if (held.established) sighted++;
								else extended++;
								if (Map.Link(neighbor, j, held, owner.PixelSigma, held.established && Refines(held, neighbor))) touched.Add(held);
								continue;
							}

							landmark = Map.CreateLandmark(neighbor, j, owner.PixelSigma);
							started++;
							if (neighbor.sensedRanges != null && j < neighbor.sensedRanges.Length && neighbor.sensedRanges[j].IsKnown)
							{
								landmark.SetSensedRange(neighbor.sensedRanges[j]);
								sensed++;
							}
						}
						else if (landmark.established) sighted++;
						else extended++;

						if (Map.Link(keyframe, i, landmark, owner.PixelSigma, landmark.established && Refines(landmark, keyframe))) touched.Add(landmark);
					}
				}
			}

			// the fits on a worker, against the node poses as they are now; the unlinking back here
			NodePoseSnapshot nodes;
			using (new AndroidTrace("VisualMapper.NodePoseSnapshot"))
			using (SnapshotMarker.Auto())
				nodes = new NodePoseSnapshot(Map.Anchoring, touched);
			Landmark[] fitting = new Landmark[touched.Count];
			touched.CopyTo(fitting);
			int[] offsets = new int[fitting.Length + 1];
			for (int i = 0; i < fitting.Length; i++) offsets[i + 1] = offsets[i] + fitting[i].observations.Count;
			if (fitSightings.Length < offsets[^1]) fitSightings = new Observation[math.ceilpow2(offsets[^1])];
			for (int i = 0; i < fitting.Length; i++) fitting[i].observations.CopyTo(fitSightings, offsets[i]);
			Landmark.Fitted[] fits = new Landmark.Fitted[fitting.Length];
			await Awaitable.BackgroundThreadAsync();
			try
			{
				using AndroidTrace fitTrace = new("VisualMapper.FitLandmarks");
				for (int i = 0; i < fitting.Length; i++)
					fits[i] = fitting[i].Fit(fitSightings.AsSpan(offsets[i], offsets[i + 1] - offsets[i]), nodes);
			}
			finally
			{
				Array.Clear(fitSightings, 0, offsets[^1]);
				await Awaitable.MainThreadAsync();
			}

			if (!owner || Map.Generation != mapGeneration || !Map.Holds(keyframe)) return;
			using AndroidTrace trace = new("VisualMapper.ApplyLandmarks");
			if (fitting.Length > 0) Map.NoteLandmarksFitted();
			int dropped = 0, refined = 0;
			for (int i = 0; i < fitting.Length; i++)
			{
				Landmark l = fitting[i];
				float before = l.inverseDepth, sigma = l.inverseDepthSigma;
				List<Observation> rejected = l.Apply(fits[i]);
				if (before != l.inverseDepth || sigma != l.inverseDepthSigma)
				{
					Map.NoteDepthChanged(l);
					if (l.established) refined++;
				}

				if (rejected == null) continue;
				foreach (Observation o in rejected) Map.Unlink(o);
				dropped += rejected.Count;
			}

			// founded: once a third view of its own stretch of tracking has checked it, and the views
			// have ranged it well (or there are enough of them that more won't help), a landmark is
			// fixed for good
			foreach (Landmark l in fitting)
				if (!l.established && l.observations.Count >= settings.establishedMinViews && float.IsFinite(l.inverseDepthSigma) &&
				    (l.inverseDepthSigma <= settings.establishedDepthSigma * l.inverseDepth || l.observations.Count >= settings.establishedViews))
				{
					Map.Establish(l);
					if (Map.refineEstablished) refining.Add(l);
				}

			StopRefiningThoseLeftBehind(keyframe.node);
			Mapping.added++;
			// a view no other keyframe shares (a glance, mostly) triangulates nothing until a
			// second view of it comes: take the next sharp frame at once, while it's still in sight
			nextMapping = Time.unscaledTime + (matched.Count == 0 ? 0 : settings.mappingInterval);
			owner.RaiseKeyframeAdded(keyframe);
			LogKeyframe(keyframe, $"{matched.Count} trusted neighbors{lonely}, {extended} sightings extended tracks, {sighted} sighted established landmarks, {started} started ({sensed} ranged by the depth sensor), {dropped} rejected, {refined} refined");
		}

		// farther along the same walk, a view away from the last that did, and room for it
		private bool Refines(Landmark landmark, VisualKeyframe keyframe)
		{
			if (!Map.refineEstablished || landmark.owner != Map.LocalOwner || landmark.observations.Count == 0 || landmark.observations.Count >= settings.refineMaxViews) return false;
			if (Anchoring.WalkDrift(landmark.node, keyframe.node) > settings.refineWalkDrift) return false;
			Observation last = landmark.observations[^1];
			return Landmark.TryCamera(Anchoring, last.node, last.cameraInNode, out Pose lastCamera) &&
			       Vector3.Distance(lastCamera.position, keyframe.camera.position) >= settings.refineMinBaseline;
		}

		private void StopRefiningThoseLeftBehind(ulong node)
		{
			for (int i = refining.Count - 1; i >= 0; i--)
			{
				Landmark l = refining[i];
				if (l.references > 0 && Anchoring.WalkDrift(l.node, node) <= settings.refineWalkDrift && l.observations.Count < settings.refineMaxViews) continue;
				Map.StopRefining(l);
				refining[i] = refining[^1];
				refining.RemoveAt(refining.Count - 1);
			}
		}

		[System.Diagnostics.Conditional("DEBUG")]
		private void LogKeyframe(VisualKeyframe keyframe, string summary)
		{
			Frames.Note(keyframe.frame, $"keyframe in slot {keyframe.slot}: {summary}");
			Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, owner, "[{0}] keyframe {1}, {2} landmarks: {3}", nameof(VisualLocalizer), Map.Count, Map.LandmarkCount, summary);
		}
	}
}
