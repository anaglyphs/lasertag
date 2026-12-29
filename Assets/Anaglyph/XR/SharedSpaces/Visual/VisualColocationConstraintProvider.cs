using System.Collections.Generic;
using System.Threading;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR;
using Anaglyph.XR.DepthKit.EnvScanning.Registration;
using Anaglyph.XR.VisualLocalization;
using Unity.Mathematics;
using UnityEngine;
using Phase = Anaglyph.XR.SharedSpaces.CanonAlignment.Phase;
using Purpose = Anaglyph.XR.SharedSpaces.MeasurementPurpose;

namespace Anaglyph.XR.SharedSpaces
{
	/// <summary>
	/// Colocation, relocalization and drift correction from one camera landmark map per
	/// headset (<see cref="VisualLocalizer"/>, its keyframes hung off a
	/// <see cref="TrackAnchoring"/>). Needs no scan of its own to colocate: a joiner's scan
	/// stays shut until it is aligned, and the authority's snapshot goes straight into it.
	///
	/// Every headset shares the views that add to what all of them hold (<see cref="VisualMapSync"/>),
	/// and a joiner aligns by localizing against them on its own GPU. A headset relocalizing after a
	/// recenter queries its own map. Once aligned, a <see cref="KeyframeGraph"/> over every headset's
	/// laps moves the views to where the laps agree, and where it puts this headset's tracking is
	/// the constraint the colocator's fit follows. Results only count once a
	/// <see cref="MeasurementGate"/> lets them through.
	///
	/// Where the runtime shares anchors, the authority also shares one (<see cref="SessionAnchor"/>):
	/// a joiner that finds it is aligned at once, without waiting for a camera match, and a headset
	/// with no camera stays on it, the only thing it has to follow.
	///
	/// An authority with no rig keeps the map, the graph and the scan but has no frame or anchor
	/// to give: the headset it names (<see cref="FrameStandIn"/>) gives both.
	/// </summary>
	[RequireComponent(typeof(VisualLocalizer))]
	public class VisualColocationConstraintProvider : MonoBehaviour
	{
		[SerializeField] private bool queriesEnabled = true;
		[SerializeField] private float queryInterval = 1f;
		[Tooltip("Seconds between a joiner's queries while it searches for the authority's frame: each starts once the last is done")]
		[SerializeField] private float searchQueryInterval = 0.2f;
		[Tooltip("Views a colocating or relocalizing query tries: similar-looking views often outrank the one that shows the same place")]
		[SerializeField] private int searchViews = 5;
		[Tooltip("A joiner's query is solved together with its queries just before it, up to this many frames in all: tracking holds them rigidly together, so their matches add up and the baseline between them pins translation. 1 for each frame alone")]
		[SerializeField] private int joinFrames = 4;
		[Tooltip("A joiner aligns on its first result that passes the gate, and the watch overturns it if other views say another place. Off: two results have to agree first")]
		[SerializeField] private bool joinOnOneResult = true;
		[Tooltip("Seconds back a frame may be to join a joiner's solve")]
		[SerializeField] private float joinFrameWindow = 6f;
		[Tooltip("While its alignment is rough a joiner goes on solving its latest frames together, and a result takes the alignment's place when its translation sigma is within this share of the one in force: as the joiner moves, frames from apart pin what one standing point can't")]
		[SerializeField] private float refineSigmaShare = 0.7f;
		[Tooltip("The authority shares one anchor through the headset runtime, and joiners align by it as soon as they find it. Camera matching runs alongside and aligns whoever it reaches first")]
		[SerializeField] private bool shareSessionAnchor = true;

		[Tooltip("Ranges new views' features against the depth frame; none assigned, landmarks are ranged by triangulation alone")]
		[SerializeField] private ComputeShader depthRayCast;
		[SerializeField] private DepthFeatureRangeSensor.Settings depthRangeSettings = new();
		[SerializeField] private MeasurementGate.Settings gateSettings = new();
		[SerializeField] private AlignmentWatch.Settings watchSettings = new();
		[SerializeField] private UnfamiliarPlaceVerdict.Settings unfamiliarPlaceSettings = new();
		[SerializeField] private KeyframeGraph.Settings graphSettings = new();

		[Tooltip("Seconds before retrying a query whose frame was skipped (the head turning too fast to capture sharply): a skipped frame doesn't use up the interval")]
		[SerializeField] private float blurredRetry = 0.25f;
		[Tooltip("Seconds a new view waits before it is sent to the other headsets, for the views after it to range its landmarks")]
		[SerializeField] private float mapSettleSeconds = 3f;

		private class Pending
		{
			public VisualQuery query;
			public Purpose purpose;
			public int epoch;
			public int generation, mapGeneration;
			public Phase phase;
			public float path;
			// the map points the solve stood on
			public Vector3[] features;
			public int frameInliers = -1;
		}

		// a joiner's recent queries against the authority's map, in the tracking space of joinPoolEpoch
		private readonly QueryPool joinPool = new();
		private int joinPoolEpoch = -1;

		private float nextQuery;
		private bool queryInFlight;

		private VisualLocalizer localizer;
		private readonly TrackAnchoring track = new();
		private KeyframeGraph graph;
		private VisualAlignmentDebugView debugView;
		private MeasurementGate gate;
		private AlignmentWatch watch;
		private UnfamiliarPlaceVerdict unfamiliarPlace;
		private readonly AlignmentHints hints = new();
		private bool relocalizingAgainstAGuess;
		private float nextCheck;
		private ColocationLog log;
		private DepthFeatureRangeSensor rangeSensor;

		public static VisualColocationConstraintProvider Instance { get; private set; }

		private CanonAlignment alignment;
		private SessionAnchor sessionAnchor;
		private FrameStandIn standIn;
		// the authority's map this headset last gave its own frame to; -1 for none
		private int foundedMapEpoch = -1;
		private float nextFrameLostReport;
		private const float FrameLostReportSeconds = 5f;
		// the authority's map the published session anchor belongs to, for an authority that doesn't make it
		private int anchorMapEpoch = -1;

		/// <summary>Answers whether the headset reaches the internet, which sharing or downloading the session anchor needs. Asked every 2 seconds at most. No answerer means it does.</summary>
		public IInternetAccess InternetAccess { get; set; }

		private bool HasInternet => InternetAccess == null || InternetAccess.HasInternet;

		/// <summary>The alignment found against the authority's frame, its phase, and the drift correction on top of it.</summary>
		public CanonAlignment Alignment => alignment;

		public bool IsAvailable => EnvScanner.Instance != null && MainXRRig.Instance != null;
		public bool IsRunning => alignment.IsRunning;

		// the camera has shown this headset a frame: it can match views against a map
		private bool SeesByCamera => localizer.IsAvailable && localizer.CameraDelivers;

		private int trackingChangedFrame = -1;

		public bool TrackingReady
		{
			get => localizer.TrackingReady;
			set
			{
				if (localizer.TrackingReady == value) return;
				localizer.TrackingReady = value;
				if (!value) alignment.InvalidateTracking("tracking lost");
				else ResetPoseHistory();
			}
		}

		private void ResetPoseHistory()
		{
			trackingChangedFrame = Time.frameCount;
			if (HeadPoseHistory.Instance) HeadPoseHistory.Instance.SetTrackingReady(TrackingReady);
		}

		private void HandleTrackingInvalidated()
		{
			ResetPoseHistory();
			localizer.InvalidateTracking();
			joinPool.Clear();
			gate.Clear();
			hints.Clear();
			anchorFollowedIn = -1;
			unfamiliarPlace.BeginLooking(Time.unscaledTime, relocalizingAgainstAGuess);
		}

		/// <summary>What the player can do to help while this headset looks for where it is: none once aligned, or with no camera to look with.</summary>
		public AlignmentHint Hint
		{
			get
			{
				if (!IsRunning || !TrackingReady || !SeesByCamera || localizer.CameraStalled) return AlignmentHint.None;
				return alignment.CurrentPhase switch
				{
					Phase.Searching => HasMapToMatch ? hints.Current : AlignmentHint.DownloadingMap,
					Phase.Relocalizing => hints.Current,
					_ => AlignmentHint.None,
				};
			}
		}

		private bool HasMapToMatch => mapSync != null && mapSync.HasHostMap && localizer.Map.Count > 0;

		/// <summary>This joiner's alignment hasn't been confirmed yet: what it would share with the others should wait.</summary>
		public bool AlignmentUnconfirmed => alignmentIsRough || watch.HoldsContributions(Time.unscaledTime);

		private bool HoldContributions() => AlignmentUnconfirmed ||
			!SyncBus.IsAuthority && (!HasUsableAlignment || !mapSync.HasHostMap);

		private bool CanRelocalize() => SeesByCamera && localizer.Map.Count > 0 && !HasPartialHostMap &&
			(SyncBus.IsAuthority || !AlignmentUnconfirmed && mapSync is { HasHostMap: true });

		// the alignment in force passed only the rough gate: a tighter result takes its place when one comes
		private bool alignmentIsRough;
		// the translation sigma of the result the alignment in force was applied from, meters
		private float alignmentSigma;

#if UNITY_EDITOR
		/// <summary>Degrees the next alignment is turned by, about what it stood on: the only way to test recovering from a wrong one on demand.</summary>
		public float MisalignNextAlignmentForTests { get; set; }
		/// <summary>Seconds the next alignment goes unchecked, so what it would share spreads before it can be overturned.</summary>
		public float HoldNextCheckForTests { get; set; }
#endif

		public void StartProviding()
		{
			alignment.Start();
			if (Colocator.Instance != null)
			{
				Colocator.Instance.Fitted -= OnFitted;
				Colocator.Instance.Fitted += OnFitted;
			}
		}

		public void StopProviding()
		{
			// Withdraw the previous frame's anchor before announcing a new frame to joiners.
			if (SyncBus.Active && SyncBus.IsAuthority) sessionAnchor.Drop();
			alignment.Stop();
			if (Colocator.Instance != null) Colocator.Instance.Fitted -= OnFitted;
		}

		private static string LogTag => $"[{nameof(VisualColocationConstraintProvider)}]";

		public TrackAnchoring Track => track;
		public KeyframeGraph Graph => graph;

		/// <summary>
		/// Raised while relocalizing, when views kept coming and none found the map: the headset is
		/// somewhere the map doesn't cover. Whoever owns the map saves or swaps it here; what is left
		/// of it afterwards is dropped, and the rig takes its role's own alignment.
		/// </summary>
		public event System.Action PlaceUnfamiliar = delegate { };

		/// <summary>The current frame is still in use. Keep looking even in an unfamiliar place.</summary>
		public bool KeepFrame
		{
			get => alignment.KeepFrame;
			set => alignment.KeepFrame = value;
		}

		public VisualLocalizationResult LastResult { get; private set; }
		public string LastOutcome => log.LastOutcome;

		/// <summary>Recent outcomes, oldest first, each stamped with the realtime it happened at.</summary>
		public IEnumerable<string> RecentOutcomes => log.Recent;

		/// <summary>A line among the outcomes from whoever owns the map being aligned to: which was loaded, why it was dropped.</summary>
		public void Note(string message) => log.Note(message);

		/// <summary>The latest attempt and what came of it, for diagnosis.</summary>
		public string LastAttemptDescription => LastOutcome ?? "none";

		/// <summary>
		/// Relocalizes against the map as it stands, a map just loaded for the space: the rig
		/// goes where the map says, as after a recenter. False when there is nothing to do it with.
		/// </summary>
		/// <param name="mapIsAGuess">The map may well be of another place: it is given up sooner (<see cref="UnfamiliarPlaceVerdict.Settings.secondsForAGuess"/>).</param>
		public bool RelocalizeAgainstMap(bool mapIsAGuess = false)
		{
			relocalizingAgainstAGuess = mapIsAGuess;
			return localizer.Map.Count > 0 && alignment.BeginRelocalize("saved map", waitForCamera: true);
		}

		/// <summary>The map as it stands with the graph it hangs off, to save. Main thread.</summary>
		public VisualMapData SnapshotMap()
		{
			VisualMapData data = VisualMapFile.Snapshot(localizer.Map, pose => pose, Quaternion.identity, null, track.Raw, graph.WireNode);
			data.graph = graph.Encode();
			return data;
		}

		public async Awaitable<VisualMapData> SnapshotMapAsync(CancellationToken token)
		{
			VisualMap map = localizer.Map;
			uint owner = graph.Owner;
			int generation = alignment.Generation;
			VisualMapData data = await VisualMapFile.SnapshotRawAsync(map, track.Raw, graph.WireNode, token);
			if (data == null || graph.Owner != owner || localizer.Map != map || alignment.Generation != generation) return null;

			// Views and landmarks are relative to their knots. Capture the solved graph in one pass.
			using AndroidTrace trace = new("VisualMap.SnapshotGraph");
			data.graph = graph.Encode();
			return data;
		}

		/// <summary>
		/// Replaces the map and its graph with saved ones, each view on the knot it was made on, all
		/// free to move as the graph learns more. False when the file has no graph to hang them off,
		/// leaving things as they were.
		/// </summary>
		public bool RestoreMap(VisualMapData data)
		{
			if (data.graph == null || data.graph.Length == 0) return false;
			localizer.Map.Clear();
			if (!graph.Decode(data.graph)) return false;

			// one part per owner: a landmark's id means something only within its owner's
			Dictionary<uint, VisualMapData> byOwner = new();
			VisualMapData PartOf(uint owner)
			{
				if (!byOwner.TryGetValue(owner, out VisualMapData part)) byOwner[owner] = part = new VisualMapData { owner = owner };
				return part;
			}

			foreach (VisualMapData.Keyframe k in data.keyframes) PartOf(k.owner).keyframes.Add(k);
			foreach (VisualMapData.Landmark l in data.landmarks) PartOf(l.owner).landmarks.Add(l);
			foreach (VisualMapData part in byOwner.Values)
				localizer.Map.Merge(part, pose => pose, Quaternion.identity, localizer.PixelSigma, new Dictionary<int, int>(), false);
			localizer.Map.RefreshPlacement();
			return true;
		}

		private void Awake()
		{
			Instance = this;
			localizer = GetComponent<VisualLocalizer>();
			log = new ColocationLog(this, LogTag, localizer);
			if (depthRayCast != null && SystemInfo.supportsComputeShaders)
				localizer.RangeSensor = rangeSensor = new DepthFeatureRangeSensor(depthRayCast, XFeatExtractor.MaxKeypoints, depthRangeSettings);
			gate = new MeasurementGate(gateSettings);
			watch = new AlignmentWatch(watchSettings, gateSettings.places);
			unfamiliarPlace = new UnfamiliarPlaceVerdict(unfamiliarPlaceSettings);
			graph = new KeyframeGraph(graphSettings, localizer, track);
			track.KnotFor = graph.KnotFor;
			alignment = new CanonAlignment(LogTag, () => IsAvailable, CanRelocalize);
			sessionAnchor = new SessionAnchor(CanonOf, () => HasInternet, message => log.Outcome(message));
			standIn = new FrameStandIn();
			localizer.KeyframeExtracted += graph.Add;
		}

		private void Start()
		{
			// keyframes hang off this headset's track; the localizer's map exists from its Awake
			localizer.Anchoring = track;
			localizer.Map.LocalOwner = graph.Owner;
			localizer.Map.Evicted += graph.OnEvicted;
			localizer.Map.Cleared += graph.Clear;
			localizer.Map.GenerationChanged += HandleMapGenerationChanged;
			debugView = new VisualAlignmentDebugView(localizer, graph);
			// the map's frame is gone when the scan is
			if (EnvScanner.Instance != null) EnvScanner.Instance.Cleared += ClearMap;
			alignment.TrackingInvalidated += HandleTrackingInvalidated;
			alignment.PhaseChanged += OnPhaseChanged;
			localizer.Urgent = alignment.CurrentPhase is Phase.Searching or Phase.Relocalizing;
			alignment.FrameAbandoned += ClearScan;
			mapSync = new VisualMapSync(localizer, graph, track, LogTag, message => log.Outcome(message), HoldContributions) { SettleSeconds = mapSettleSeconds };
			mapSync.HostMapReceived += OnHostMapReceived;
			graphSync = new KeyframeGraphSync(graph, HoldContributions);
		}

		private VisualMapSync mapSync;

		/// <summary>Seconds a new view waits before it is sent to the other headsets.</summary>
		public float MapSettleSeconds
		{
			get => mapSync?.SettleSeconds ?? 0;
			set { if (mapSync != null) mapSync.SettleSeconds = value; }
		}
		private KeyframeGraphSync graphSync;

		// the authority's map replaced this joiner's while it was aligned (its own was cleared): found against it
		// again, by the session anchor where it is tracked, which says the same as before of the new map
		private void OnHostMapReceived()
		{
			if (alignment.CurrentPhase != Phase.Aligned) return;
			if (TryGetSessionAnchor(out Pose live, out Pose canon)) AlignToSessionAnchor(live, canon);
			else if (SeesByCamera) alignment.BeginRelocalize("the authority's map arrived");
		}

		private void OnDestroy()
		{
			if (Colocator.Instance != null) Colocator.Instance.Fitted -= OnFitted;
			alignment.TrackingInvalidated -= HandleTrackingInvalidated;
			alignment.Dispose();
			sessionAnchor.Dispose();
			standIn.Dispose();
			if (localizer && ReferenceEquals(localizer.RangeSensor, rangeSensor)) localizer.RangeSensor = null;
			rangeSensor?.Dispose();
			mapSync?.Dispose();
			graphSync?.Dispose();
			if (localizer)
			{
				localizer.Map.Evicted -= graph.OnEvicted;
				localizer.Map.Cleared -= graph.Clear;
				localizer.Map.GenerationChanged -= HandleMapGenerationChanged;
				localizer.KeyframeExtracted -= graph.Add;
			}
			graph.Dispose();
			debugView?.Dispose();
			if (EnvScanner.Instance != null) EnvScanner.Instance.Cleared -= ClearMap;
			alignment.PhaseChanged -= OnPhaseChanged;
			alignment.FrameAbandoned -= ClearScan;
			if (Instance == this) Instance = null;
		}

		/// <summary>Drops the map, its graph and track: the frame they were built in is gone (the scan cleared, or the space's frame changed).</summary>
		public void ClearMap()
		{
			if (localizer.Map.Count > 0)
				Debug.Log($"{LogTag} map cleared ({localizer.Quality}): its frame is gone");
			localizer.Map.Clear();
			graph.Clear();
			track.Clear();
			gate.Clear();
			watch.End();
		}

		// the scan was built in a frame that is gone
		private static void ClearScan()
		{
			if (EnvScanner.Instance != null) EnvScanner.Instance.Clear();
		}

		private void HandleMapGenerationChanged()
		{
			joinPool.Clear();
			gate.Clear();
			unfamiliarPlace.BeginLooking(Time.unscaledTime, relocalizingAgainstAGuess);
		}

		private void OnPhaseChanged(Phase phase)
		{
			localizer.Urgent = phase is Phase.Searching or Phase.Relocalizing;
			if (localizer.Urgent) nextQuery = Time.unscaledTime;
			// searching means this world is not canon, whatever the map was built in
			if (phase == Phase.Searching) ClearMap();
			// nothing more goes into the graph until a fresh match says where this tracking is
			if (phase == Phase.Relocalizing) graph.DropWaiting();
			if (phase != Phase.Aligned) watch.End();
			gate.Clear();
			relocalizingAgainstAGuess &= phase == Phase.Relocalizing;
			unfamiliarPlace.BeginLooking(Time.unscaledTime, relocalizingAgainstAGuess);
			// frames from the search go on being solved with those after a rough alignment
			if (phase == Phase.Stopped) localizer.InvalidateTracking();
			if (phase != Phase.Aligned) joinPool.Clear();
			alignmentIsRough = false;
			hints.Clear();
		}

		// ---- asking ------------------------------------------------------------

		private void Update()
		{
			using AndroidTrace trace = new("VisualAlignment.Update");
			track.Model = Colocator.Instance != null ? Colocator.Instance.DriftRates : DriftModel.Default;
			// a joiner that took over as the authority is canon now
			if (SyncBus.IsAuthority && watch.Watching) watch.End();
			alignment.Update();
			// a view mapped under a search or a rough alignment would hold the next alignment to where that one put it
			localizer.MappingPaused = !TrackingReady || IsRunning && (SavedMapIsLoading || alignment.CurrentPhase != Phase.Aligned || alignmentIsRough);
			UpdateStandIn();
			UpdateSessionAnchor();
			if (TrackingReady) track.Update(alignment);
			graph.Update();
			graphSync?.Update();
			// a headset with no camera has nothing to match the authority's map with
			mapSync?.Update(IsRunning && SeesByCamera);

			if (!TrackingReady || !queriesEnabled || queryInFlight || Time.unscaledTime < nextQuery || !SeesByCamera || !AppFocus.IsFocused) return;

			if (!NeedsCapture(out Purpose purpose)) return;
			nextQuery = Time.unscaledTime + (purpose is Purpose.Colocate or Purpose.Relocalize ? searchQueryInterval : queryInterval);
			Run(purpose);
		}

		// a frame to capture: colocating, relocalizing, or checking a joiner's alignment
		private bool NeedsCapture(out Purpose purpose)
		{
			switch (alignment.CurrentPhase)
			{
				case Phase.Searching:
					// the authority's map, matched here once it has come
					purpose = Purpose.Colocate;
					if (HasMapToMatch) return true;
					NoteWaiting($"Colocate: waiting for the authority's map ({localizer.Map.Count} views here)");
					return false;

				case Phase.Relocalizing:
					purpose = Purpose.Relocalize;
					return SyncBus.IsAuthority ? localizer.Map.Count > 0 : HasMapToMatch;

				case Phase.Aligned:
					purpose = Purpose.Check;
					if (!watch.Watching || !HasMapToMatch || Time.unscaledTime < nextCheck) return false;
					// a rough alignment goes on being checked at the search's pace, confirmed or not
					nextCheck = Time.unscaledTime + (alignmentIsRough ? watchSettings.checkSeconds : watch.CheckSeconds);
					return true;

				default:
					purpose = default;
					return false;
			}
		}

		private const float WaitingNoteSeconds = 2f;
		private float nextWaitingNote;

		// why no query is being solved, at most every few seconds
		private void NoteWaiting(string message)
		{
			if (Time.unscaledTime < nextWaitingNote) return;
			nextWaitingNote = Time.unscaledTime + WaitingNoteSeconds;
			log.Outcome(message);
		}

		/// <summary>Captures the current frame, localizes it and considers the result.</summary>
		private async void Run(Purpose purpose)
		{
			using AndroidTrace.Latency latency = new("VisualAlignment.Query latency");
			queryInFlight = true;
			try
			{
				Pending p = new()
				{
					phase = alignment.CurrentPhase,
					mapGeneration = localizer.Map.Generation,
					path = track.Path,
					purpose = purpose,
					epoch = alignment.FrameEpoch,
					generation = alignment.Generation,
					query = await localizer.CaptureQueryAsync(),
				};

				if (!IsCurrent(p)) return;
				if (p.query == null)
				{
					// A missing image and a blurred one both warrant another attempt soon.
					nextQuery = Time.unscaledTime + blurredRetry;
					if (purpose == Purpose.Check) nextCheck = Time.unscaledTime + blurredRetry;
					if (purpose is Purpose.Colocate or Purpose.Relocalize)
					{
						if (localizer.LastFrameBlurred)
						{
							NoteWaiting($"{purpose}: no sharp frame to match");
							hints.Observe(AlignmentHint.LookSlower, Time.unscaledTime);
						}
						else
						{
							NoteWaiting($"{purpose}: no camera frame with a tracking pose");
							hints.Clear();
						}
					}
					return;
				}

				if (HeadPoseHistory.Instance && HeadPoseHistory.Instance.TryGetPath(p.query.timestampNs, out float path))
					p.path = path;
				await Localize(p);
			}
			finally
			{
				queryInFlight = false;
			}
		}

		private bool IsCurrent(Pending p) =>
			this && TrackingReady && p.phase == alignment.CurrentPhase && p.mapGeneration == localizer.Map.Generation &&
			p.epoch == alignment.FrameEpoch && p.generation == alignment.Generation && (SyncBus.IsAuthority || HasMapToMatch);

		private async Awaitable Localize(Pending p)
		{
			// a joiner matching the authority's map is waiting on it: the urgent pace
			LocalizeOptions options = new() { urgent = p.purpose == Purpose.Colocate, maxViews = searchViews, skipOwnViews = p.purpose == Purpose.Check };
			bool refining = p.purpose == Purpose.Check && alignmentIsRough;
			if ((p.purpose == Purpose.Colocate || refining) && joinFrames > 1) options.pool = JoinPoolFor(p.epoch);

			VisualLocalizationResult result = await localizer.LocalizeAsync(p.query, options);
			if (!IsCurrent(p)) return;
			LastResult = result;
			p.features = result.inlierPoints;
			if (result.frames > 1)
			{
				if (result.frameInliers == 0) return;
				p.frameInliers = result.frameInliers;
			}

			if (p.purpose is Purpose.Colocate or Purpose.Relocalize)
				hints.Observe(HintFor(p, result), Time.unscaledTime);
			Consider(p, result.pose, result.anchorNode, result.ToString());
			if (p.purpose == Purpose.Relocalize) ConsiderPlaceUnfamiliar(p, result);
		}

		// read as the unfamiliar-place verdict reads a view: too plain to say anything, found the map, or found nothing
		private AlignmentHint HintFor(Pending p, in VisualLocalizationResult result)
		{
			if (result.Success && result.pose.inliers >= unfamiliarPlaceSettings.inliersThatFoundTheMap) return AlignmentHint.HoldSteady;
			if (p.query.features.Count < unfamiliarPlaceSettings.minFeatures) return AlignmentHint.LookAtDetail;
			return p.purpose == Purpose.Colocate ? AlignmentHint.LookWhereOthersHave : AlignmentHint.LookWherePlayedBefore;
		}

		private void ConsiderPlaceUnfamiliar(Pending p, in VisualLocalizationResult result)
		{
			if (!IsCurrent(p)) return;
			if (KeepFrame || !unfamiliarPlace.Add(Time.unscaledTime, p.query.features.Count, result.Success, result.pose.inliers)) return;

			log.Outcome($"Relocalize: this place is not the map's ({result})");
			PlaceUnfamiliar.Invoke();
			if (KeepFrame || alignment.CurrentPhase != Phase.Relocalizing) return;
			ClearMap();
			alignment.AbandonRelocalization();
		}

		// frames from before a recenter stand in a tracking space that is gone
		private QueryPool JoinPoolFor(int epoch)
		{
			if (epoch != joinPoolEpoch) joinPool.Clear();
			joinPoolEpoch = epoch;
			joinPool.maxFrames = joinFrames;
			joinPool.maxSeconds = joinFrameWindow;
			return joinPool;
		}

		// ---- deciding ----------------------------------------------------------

		/// <summary>
		/// A solved query: gated, agreed with a second frame (a joiner's first alignment stands on
		/// one, for the watch to confirm or overturn), then applied as the alignment, or weighed
		/// against the one in force (checking).
		/// </summary>
		private void Consider(Pending p, GravityPnPResult pose, ulong anchor, string description)
		{
			using AndroidTrace trace = new("VisualAlignment.Consider");
			if (!IsRunning) return;
			log.About(p.query);

			// the frame the query was captured in has to still be the one aligned against
			if (!IsCurrent(p))
			{
				log.Outcome($"{p.purpose}: discarded, the alignment changed while localizing ({description})");
				return;
			}

			float3 camera = p.query.camera.position;
			Pose4 correction = new(pose.translation, pose.yaw);
			float reach = MeasurementGate.Reach(pose.cameraCenter, p.features);
			string rejection = gate.Rejection(pose, reach);

			// a joiner's alignment is watched, and what it would share waits: one result is enough to stand
			// on, and a rough one enough to start from
			bool watched = joinOnOneResult && p.purpose == Purpose.Colocate && !SyncBus.IsAuthority;
			bool refining = p.purpose == Purpose.Check && alignmentIsRough;
			// a result that may be rough is held to the rough gate alone: what it says is why a joiner is still waiting
			bool rough = false;
			if ((watched || refining) && rejection != null)
			{
				rejection = gate.Rejection(pose, reach, rough: true);
				rough = rejection == null;
				if (!rough && watched && gate.LooseResultsAgree(pose, correction, camera, p.epoch, Time.unscaledTime))
				{
					rough = true;
					rejection = null;
					description = $"loose alone, agreeing with those before it: {description}";
				}
			}

			// relocalizing has no watch to undo it: several results in a row at one place stand in for one tight one
			bool steady = p.purpose == Purpose.Relocalize && gate.SteadyResultsAgree(pose, correction, camera, p.epoch, Time.unscaledTime);
			if (steady) rejection = null;

			// a rough result is worth the jump only when it is tighter than the rough one in force: otherwise it
			// only says whether the place is the same
			bool sameOrOther = rough && refining && pose.translationSigma > refineSigmaShare * alignmentSigma;
			// a frame that fails says nothing against the candidate: it stays for the next good one
			if (rejection != null)
			{
				// a check every second finding nothing near isn't news
				if (p.purpose != Purpose.Check) log.Outcome($"{p.purpose}: not accepted, {rejection} ({description})");
				return;
			}

			MeasurementGate.Frame frame = new()
			{
				purpose = p.purpose, generation = p.generation, epoch = p.epoch,
				camera = camera,
				correction = correction, solve = pose, features = p.features, frameInliers = p.frameInliers,
				spaceInMap = correction * SpaceOf(p.query),
				cameraInSpace = p.query.cameraInTrackingSpace.position,
				forwardInSpace = p.query.cameraInTrackingSpace.forward,
			};

			if (sameOrOther || (p.purpose == Purpose.Check && !alignmentIsRough))
			{
				Check(frame, p.path, description);
				return;
			}

			// a check that passed the gate is tighter than the rough alignment it checks: it takes its place
			if (!gate.TryAgree(frame, out MeasurementGate.Agreed agreed, watched || refining || steady))
			{
				log.Outcome($"{p.purpose}: candidate {correction}, {gate.HeldBack ?? "waiting for a second frame to agree"} ({description})");
				// the confirming frame at once, while the old views are still in sight
				nextQuery = Time.unscaledTime;
				return;
			}

			if (agreed.alone) description = $"one frame, confident enough alone: {description}";
			if (refining) description = $"{(rough ? "tighter, still rough" : "tight")}, in place of the rough alignment: {description}";
			else if (rough) description = $"rough, until a closer view or the graph refines it: {description}";
			else if (steady && agreed.provisional) description = $"several results in a row at one place: {description}";
			else if (agreed.provisional) description = $"one frame, provisional until another view agrees: {description}";
#if UNITY_EDITOR
			if (MisalignNextAlignmentForTests != 0)
			{
				Pose4 turn = new(float3.zero, math.radians(MisalignNextAlignmentForTests));
				agreed.correction = new Pose4(agreed.focus - turn.Apply(agreed.focus), turn.yaw) * agreed.correction;
				MisalignNextAlignmentForTests = 0;
			}
#endif
			ApplyAlignment(p, agreed, anchor, description, rough, pose.translationSigma);
		}

		private void ApplyAlignment(Pending p, in MeasurementGate.Agreed agreed, ulong anchor, string description, bool rough, float sigma)
		{
			using AndroidTrace trace = new("VisualAlignment.Apply");
			if (!IsAvailable)
			{
				log.Outcome($"{p.purpose}: not applied, {agreed.correction} found while the rig or scanner is missing");
				return;
			}

			if (!SyncBus.IsAuthority)
			{
				watch.Begin(agreed.witnesses, agreed.correction * SpaceOf(p.query), p.path, Time.unscaledTime);
				nextCheck = Time.unscaledTime + watch.CheckSeconds;
#if UNITY_EDITOR
				nextCheck += HoldNextCheckForTests;
				HoldNextCheckForTests = 0;
#endif
			}

			graph.LinkNextTrack(anchor, agreed.focus, agreed.sigmaTranslation, agreed.sigmaYaw);
			alignment.Apply(agreed.correction, p.query.trackingSpace);
			alignmentIsRough = rough;
			alignmentSigma = sigma;
			log.Outcome($"{p.purpose}: applied {agreed.correction} ({description})");
		}

		// a result against other headsets' views, with this alignment on
		private void Check(MeasurementGate.Frame frame, float path, string description)
		{
			Pose target = alignment.TargetSpacePose;
			AlignmentWatch.Verdict verdict = watch.Add(frame, Pose4.FromPose(target.position, target.rotation), path, out string why);
			if (verdict == AlignmentWatch.Verdict.None) return;
			log.Outcome($"Check: {why} ({description})");
			// walked on and still in the same place: from here the graph refines it, with this headset's own views
			if (verdict == AlignmentWatch.Verdict.Confirmed) alignmentIsRough = false;
			if (verdict != AlignmentWatch.Verdict.Overturned) return;
			List<MeasurementGate.Frame> seen = new(watch.Witnesses);
			mapSync.TakeBackShared(graph.Owner);
			alignment.AbandonAlignment(why);
			// the place just left has to be beaten by the next: it can't be joined again on one view
			gate.Recall(seen);
		}

		// ---- the session anchor -------------------------------------------------

		private void UpdateSessionAnchor()
		{
			if (!shareSessionAnchor || !SyncBus.Active || !IsRunning)
			{
				sessionAnchor.Drop();
				return;
			}

			Phase phase = alignment.CurrentPhase;
			Camera head = MainXRRig.Camera;
			if (SyncBus.IsAuthority && HasNoFrameOfItsOwn)
			{
				// its stand-in makes the anchor: the one published stays until the map it stands in is gone
				if (anchorMapEpoch != mapSync.Epoch) sessionAnchor.Drop();
				anchorMapEpoch = mapSync.Epoch;
				return;
			}

			bool standsIn = standIn.IsThisHeadset && phase == Phase.Aligned && SeesByCamera && !AlignmentUnconfirmed;
			if (SyncBus.IsAuthority || standsIn)
			{
				Pose levelAtHead = head ? new Pose(head.transform.position, Quaternion.Euler(0, head.transform.eulerAngles.y, 0)) : default;
				sessionAnchor.UpdateMaker(HasUsableAlignment && head, alignment.Generation, levelAtHead);
				return;
			}

			bool recover = phase == Phase.Searching || phase == Phase.Relocalizing && localizer.CameraStalled;
			sessionAnchor.UpdateJoiner(TrackingReady && (recover || !SeesByCamera || FollowingAnchor));
			if (recover && TryGetSessionAnchor(out Pose live, out Pose canon)) AlignToSessionAnchor(live, canon);
		}

		// ---- an authority with no rig -----------------------------------------------

		private static bool HasNoFrameOfItsOwn => MainXRRig.Instance == null;

		/// <summary>The headset the authority named to stand in for it, if it named one.</summary>
		public FrameStandIn.Assignment StandIn => standIn.Current;

		/// <summary>This headset is the one standing in for an authority with no rig.</summary>
		public bool StandsInForAuthority => standIn.IsThisHeadset;

		/// <summary>The owner's initial tracking frame is provisional until the saved map is restored.</summary>
		public bool SavedMapIsLoading { get; set; }

		/// <summary>The session anchor may already align the rig while its visual map is incomplete.</summary>
		public bool HasPartialHostMap => mapSync is { HasPartialHostMap: true };

		private bool HasUsableAlignment => TrackingReady && !SavedMapIsLoading && alignment.CurrentPhase == Phase.Aligned;

		private void UpdateStandIn()
		{
			if (!SyncBus.Active || !IsRunning)
			{
				foundedMapEpoch = -1;
				return;
			}

			if (SyncBus.IsAuthority)
			{
				if (!HasNoFrameOfItsOwn || SavedMapIsLoading || !standIn.TryChoose(mapSync.Subscribers, out ulong chosen, out bool startsOver))
				{
					standIn.Withdraw();
					return;
				}

				// with no views to find it by, what an earlier founding left here is in a frame no one holds
				if (startsOver && localizer.Map.Count == 0)
				{
					if (KeepFrame)
					{
						standIn.Withdraw();
						return;
					}

					ClearMap();
					ClearScan();
				}

				standIn.Assign(chosen, mapSync.Epoch);
				return;
			}

			FrameStandIn.Assignment named = standIn.Current;
			bool nothingToAlignTo = TrackingReady && standIn.IsThisHeadset && alignment.CurrentPhase == Phase.Searching && SeesByCamera &&
			                        mapSync.HasHostMap && mapSync.HostEpoch == named.mapEpoch && localizer.Map.Count == 0;
			if (!nothingToAlignTo || KeepFrame) return;
			if (foundedMapEpoch != named.mapEpoch) FoundFrame(named.mapEpoch);
			else if (Time.unscaledTime >= nextFrameLostReport)
			{
				nextFrameLostReport = Time.unscaledTime + FrameLostReportSeconds;
				standIn.ReportFrameLost();
			}
		}

		/// <summary>The authority has no frame and holds no views of one: this headset's frame, as it stands, is everyone's from here on.</summary>
		private void FoundFrame(ushort mapEpoch)
		{
			Camera head = MainXRRig.Camera;
			if (!head) return;
			foundedMapEpoch = mapEpoch;
			watch.End();
			graph.FoundNextTrack(head.transform.position);
			alignment.TakeOwnFrameAsCanon();
			alignmentIsRough = false;
			anchorFollowedIn = -1;
			log.Outcome("Colocate: the authority has no frame of its own, this headset's is everyone's now");
		}

		private bool TryGetSessionAnchor(out Pose live, out Pose canon)
		{
			live = canon = default;
			return shareSessionAnchor && TrackingReady && Time.frameCount > trackingChangedFrame && SyncBus.Active &&
			       !SyncBus.IsAuthority && IsAvailable && sessionAnchor.TryGetTracked(out live, out canon);
		}

		/// <summary>The rig turned about the anchor and moved, so the anchor stands where the authority says it does.</summary>
		private void AlignToSessionAnchor(Pose live, Pose canon)
		{
			Transform space = MainXRRig.TrackingSpace;
			Pose4 turn = new(float3.zero, Pose4.FromPose(Vector3.zero, canon.rotation * Quaternion.Inverse(live.rotation)).yaw);
			Pose4 worldToCanon = new((float3)canon.position - turn.Apply((float3)live.position), turn.yaw);

			watch.End();
			graph.LinkNextTrack(0, canon.position);
			alignment.Apply(worldToCanon, new Pose(space.position, space.rotation));
			alignmentIsRough = false;
			RememberAnchor(live, canon);
			log.Outcome($"Colocate: applied {worldToCanon} (the session anchor)");
		}

		// where a pose in the world as it stands belongs in the frame this headset is aligned to
		private Pose CanonOf(Pose world)
		{
			Transform space = MainXRRig.TrackingSpace;
			Pose target = alignment.TargetSpacePose;
			return new Pose(target.position + target.rotation * space.InverseTransformPoint(world.position),
				target.rotation * (Quaternion.Inverse(space.rotation) * world.rotation));
		}

		private Pose anchorInSpace, anchorCanon;
		private int anchorFollowedIn = -1;
		private int anchorEpoch;
		private System.Guid followedAnchor;

		private bool FollowingAnchor => !SyncBus.IsAuthority &&
			(!SeesByCamera || localizer.CameraStalled && anchorFollowedIn == alignment.Generation);

		private void RememberAnchor(Pose live, Pose canon)
		{
			Transform space = MainXRRig.TrackingSpace;
			anchorInSpace = new Pose(space.InverseTransformPoint(live.position), Quaternion.Inverse(space.rotation) * live.rotation);
			anchorCanon = canon;
			anchorFollowedIn = alignment.Generation;
			anchorEpoch = alignment.FrameEpoch;
			followedAnchor = sessionAnchor.PublishedGuid;
		}

		/// <summary>
		/// A headset with no camera has no views for the graph to place: it stays on the session anchor, where the
		/// runtime tracks it, or where it last did.
		/// </summary>
		private void FollowSessionAnchor(List<ColocationConstraint> results)
		{
			Transform space = MainXRRig.TrackingSpace;
			if (TryGetSessionAnchor(out Pose live, out Pose canon)) RememberAnchor(live, canon);
			else if (anchorFollowedIn != alignment.Generation || anchorEpoch != alignment.FrameEpoch ||
			         followedAnchor == System.Guid.Empty || followedAnchor != sessionAnchor.PublishedGuid) return;

			results.Add(new ColocationConstraint(
				new Pose(space.TransformPoint(anchorInSpace.position), space.rotation * anchorInSpace.rotation), anchorCanon, hasReliableRotation: true));
		}

		private static Pose4 SpaceOf(VisualQuery query) => Pose4.FromPose(query.trackingSpace.position, query.trackingSpace.rotation);

		// ---- correcting --------------------------------------------------------

		/// <summary>
		/// The colocator fit the graph's constraint and moved the rig there: the correction is
		/// where the tracking space now stands against the found alignment, the one keyframes
		/// are placed with. Until the graph has a constraint the fit only holds the alignment's
		/// own, which already carries the correction
		/// </summary>
		private void OnFitted(Pose space)
		{
			if (!IsRunning || alignment.CurrentPhase != Phase.Aligned || !graph.HasConstraints) return;

			Pose canon = alignment.CanonSpacePose;
			alignment.DriftCorrection = Pose4.FromMatrix(Matrix4x4.TRS(space.position, space.rotation, Vector3.one) *
				Matrix4x4.TRS(canon.position, canon.rotation, Vector3.one).inverse);
		}

		// ---- constraints -------------------------------------------------------

		/// <summary>Where the graph puts this headset's tracking, once it says; the found alignment's own until then.</summary>
		public void GetColocationConstraints(List<ColocationConstraint> results)
		{
			if (!HasUsableAlignment || !IsAvailable) return;
			if (FollowingAnchor) FollowSessionAnchor(results);
			else if (graph.TryTipConstraint(WorldFromPlaced, out ColocationConstraint tip)) results.Add(tip);
			else alignment.AddConstraint(results);
		}

		// from where the uncorrected alignment places things, through the tracking space as it stands
		private Matrix4x4 WorldFromPlaced
		{
			get
			{
				Pose canon = alignment.CanonSpacePose;
				return MainXRRig.TrackingSpace.localToWorldMatrix * Matrix4x4.TRS(canon.position, canon.rotation, Vector3.one).inverse;
			}
		}

		private void LateUpdate()
		{
			if (!VisualAlignmentDebugView.ShowFeatures && !VisualAlignmentDebugView.ShowGraph) return;
			if (MainXRRig.Instance == null || !MainXRRig.Camera || alignment.CurrentPhase != Phase.Aligned) return;
			debugView.Draw(MainXRRig.Camera.transform.position);
		}
	}

	/// <summary>Answers whether this device reaches the internet right now.</summary>
	public interface IInternetAccess
	{
		bool HasInternet { get; }
	}
}
