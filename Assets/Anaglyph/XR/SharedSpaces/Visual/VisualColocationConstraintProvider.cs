using System.Collections.Generic;
using Anaglyph.Debugging;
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
	/// recenter queries its own map. An aligned headset keeps measuring its drift where it can:
	/// revisits of its own map (the same place after a walk) and of other headsets' views merged
	/// into it (cross-links).
	/// Each joins a site (<see cref="DriftSites"/>), locked to the first views of its place,
	/// every site is one colocation constraint, and the colocator's fit over them aligns the rig.
	/// A <see cref="KeyframeGraph"/> over every headset's laps moves the views, and the sites locked
	/// to them, to where the laps agree. Results only count once a <see cref="MeasurementGate"/>
	/// lets them through.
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
		[SerializeField] private DriftSites.Settings siteSettings = new();
		[SerializeField] private KeyframeGraph.Settings graphSettings = new();

		[Header("Revisits (drift correction)")]
		[SerializeField] private bool loopClosure = true;
		[Tooltip("Revisits measure against the first views of a place only: later laps' views, placed by whatever the fit was then, go to the graph alone")]
		[SerializeField] private bool lockRevisits = true;
		[Tooltip("Seconds between loop closure queries, at most; none is made unless an old keyframe is near")]
		[SerializeField] private float loopInterval = 3f;
		[Tooltip("Seconds before retrying a query whose frame was skipped (the head turning too fast to capture sharply): a skipped frame doesn't use up the interval")]
		[SerializeField] private float blurredRetry = 0.25f;
		[Tooltip("Old keyframes farther than this (m) from where the graph puts the camera are not tried")]
		[SerializeField] private float loopSearchDistance = 8f;
		[Tooltip("Meters walked, at least, between a loop query and the keyframes it may close against. A correction step alone makes the views of a moment ago count as another stretch of tracking, and matching them only gives back the correction they were placed with: on device this undid a 33 cm loop closure seconds after it was made")]
		[SerializeField] private float loopMinWalk = 6f;
		[Tooltip("How well the graph is assumed to know where the camera is before a loop closure, meters: the position prior far landmarks' yaw leans on")]
		[SerializeField] private float loopCenterPriorSigma = 1f;
		[Tooltip("Seconds after a revisit makes a site before the next loop query: drift grows with the walk between measurements, so on device one every ~5 m left the fit ~4.5 cm off at the next, where one every ~2 m should leave it ~3")]
		[SerializeField] private float loopCooldown = 1f;
		[Tooltip("Meters a revisit's camera prior is taken to be off before any drift is counted: with the drift allowed over the path since the last site, how far around each projected landmark a guided loop query looks")]
		[SerializeField] private float loopSearchFloor = 0.1f;
		[Tooltip("Seconds a new view waits before it is sent to the other headsets, for the views after it to range its landmarks")]
		[SerializeField] private float mapSettleSeconds = 3f;
		[Tooltip("Features per side a loop query's LighterGlue runs attend over, when the localizer's guided matching is off: cost grows with the square, and a loop closure needs far fewer than a cold relocalization")]
		[SerializeField] private int loopMatchFeatures = 512;
		[Tooltip("An old keyframe sharing fewer descriptor matches than this with the view isn't worth a LighterGlue run (guided matching off)")]
		[SerializeField] private int loopMinMutual = 15;
		[Tooltip("Old keyframes facing more than this many degrees away from the view can't share it, and aren't tried")]
		[SerializeField] private float loopMaxViewAngle = 90f;
		[Tooltip("Every new keyframe made near old views is matched as a loop query at once, with the features mapping already extracted")]
		[SerializeField] private bool loopFromKeyframes = true;
		[Tooltip("With keyframe loop queries on, a loop query of its own (a capture, an extraction and a LighterGlue run) is made only after this many seconds without a keyframe: standing still near old views, where no new keyframe comes")]
		[SerializeField] private float loopCaptureAfterQuiet = 3f;
		[Tooltip("Recent keyframes of this stretch of tracking solved together with a loop query's frame: the baseline between them pins translation as one view can't. 1 for the frame alone")]
		[SerializeField] private int loopFrames = 3;
		[Tooltip("Seconds back a keyframe may be to join a measurement: tracking drifts little in that long, so the frames share one correction")]
		[SerializeField] private float loopFrameWindow = 4f;

		private class Pending
		{
			public VisualQuery query;
			public Purpose purpose;
			public int epoch;
			public int generation;
			// the map points the solve stood on, for the site's debug view
			public Vector3[] features;
			public int frameInliers = -1;
		}

		// a joiner's recent queries against the authority's map, in the tracking space of joinPoolEpoch
		private readonly QueryPool joinPool = new();
		private int joinPoolEpoch = -1;

		private float nextQuery;
		private float nextLoop;
		private float nextLoopTargetCheck;
		private const float LoopTargetRetry = 0.25f;
		private float nextQuietLoopLog;
		private bool queryInFlight;
		private float lastKeyframeAt;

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
		private DriftSites driftSites;
		private ColocationLog log;
		private DepthFeatureRangeSensor rangeSensor;
		private int sitesGeneration = -1, sitesEpoch = -1;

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

		/// <summary>
		/// A debugging view: holds the rig on the found alignment alone, as raw tracking has it,
		/// while everything behind it runs on (sites, their fit, and the correction keyframes are
		/// placed with), so it can be flipped either way mid-walk. The scan integrates wherever
		/// the rig is, so it smears when flipped far from the correction.
		/// </summary>
		public bool ShowRawTracking { get; set; }

		private readonly ColocationFit rawFit = new();
		private readonly List<ColocationConstraint> rawConstraints = new();

		/// <summary>The alignment found against the authority's frame, its phase, and the drift correction on top of it.</summary>
		public CanonAlignment Alignment => alignment;

		public bool IsAvailable => EnvScanner.Instance != null && MainXRRig.Instance != null;
		public bool IsRunning => alignment.IsRunning;

		// the camera has shown this headset a frame: it can match views against a map
		private bool SeesByCamera => localizer.IsAvailable && localizer.CameraDelivers;

		// a joiner with no camera stands on the session anchor as the runtime tracks it now: nothing it holds goes stale
		private bool FollowsSessionAnchor => !SeesByCamera && alignment.CurrentPhase == Phase.Aligned && anchorFollowedIn == alignment.Generation;

		/// <summary>What the player can do to help while this headset looks for where it is: none once aligned, or with no camera to look with.</summary>
		public AlignmentHint Hint
		{
			get
			{
				if (!IsRunning || !SeesByCamera) return AlignmentHint.None;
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
			alignment.Stop();
			if (Colocator.Instance != null) Colocator.Instance.Fitted -= OnFitted;
		}

		private static string LogTag => $"[{nameof(VisualColocationConstraintProvider)}]";

		public TrackAnchoring Track => track;
		public ConstraintSites Sites => driftSites.Sites;
		public KeyframeGraph Graph => graph;

		/// <summary>
		/// Every drift measurement that solved: the query, the site correction it implies (the
		/// whole correction, not the step from the one in force), the solve, the map segment it
		/// leaned on, and why it was turned down (null when
		/// it counted). For tests that know the truth.
		/// </summary>
		public event System.Action<VisualQuery, Pose4, GravityPnPResult, ulong, string> MeasurementSolved = delegate { };

		/// <summary>Raised when a measurement becomes or updates a site.</summary>
		public event System.Action<ConstraintSites.Site> SiteMeasured = delegate { };
		/// <summary>
		/// Raised while relocalizing, when views kept coming and none found the map: the headset is
		/// somewhere the map doesn't cover. Whoever owns the map saves or swaps it here; what is left
		/// of it afterwards is dropped, and the rig takes its role's own alignment.
		/// </summary>
		public event System.Action PlaceUnfamiliar = delegate { };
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
			return localizer.Map.Count > 0 && alignment.BeginRelocalize("saved map");
		}

		/// <summary>The map as it stands with the graph it hangs off, to save. Main thread.</summary>
		public VisualMapData SnapshotMap()
		{
			VisualMapData data = VisualMapFile.Snapshot(localizer.Map, pose => pose, Quaternion.identity, null, track.Raw, graph.WireNode);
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
			gate = new MeasurementGate(gateSettings, track.Drift, track.Walked);
			watch = new AlignmentWatch(watchSettings, gateSettings.places);
			unfamiliarPlace = new UnfamiliarPlaceVerdict(unfamiliarPlaceSettings);
			driftSites = new DriftSites(siteSettings);
			driftSites.Sites.WorldOf = track.WorldOf;
			graph = new KeyframeGraph(graphSettings, localizer, track);
			track.KnotFor = graph.KnotFor;
			alignment = new CanonAlignment(LogTag, () => IsAvailable && !FollowsSessionAnchor, () => SeesByCamera && localizer.Map.Count > 0);
			sessionAnchor = new SessionAnchor(CanonOf, () => HasInternet, message => log.Outcome(message));
			standIn = new FrameStandIn();
			localizer.KeyframeAdded += OnKeyframeAdded;
			localizer.KeyframeExtracted += graph.Add;
		}

		private void Start()
		{
			// keyframes hang off this headset's track; the localizer's map exists from its Awake
			localizer.Anchoring = track;
			localizer.Map.LocalOwner = graph.Owner;
			localizer.Map.Evicted += graph.OnEvicted;
			localizer.Map.Cleared += graph.Clear;
			localizer.Map.Cleared += joinPool.Clear;
			debugView = new VisualAlignmentDebugView(localizer, graph);
			// the map's frame is gone when the scan is
			if (EnvScanner.Instance != null) EnvScanner.Instance.Cleared += ClearMap;
			alignment.PhaseChanged += OnPhaseChanged;
			alignment.FrameAbandoned += ClearScan;
			mapSync = new VisualMapSync(localizer, graph, track, LogTag, message => log.Outcome(message), () => AlignmentUnconfirmed) { SettleSeconds = mapSettleSeconds };
			mapSync.HostMapReceived += OnHostMapReceived;
			graphSync = new KeyframeGraphSync(graph, () => AlignmentUnconfirmed);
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
			alignment.Dispose();
			sessionAnchor.Dispose();
			standIn.Dispose();
			rawFit.Dispose();
			if (localizer && ReferenceEquals(localizer.RangeSensor, rangeSensor)) localizer.RangeSensor = null;
			rangeSensor?.Dispose();
			mapSync?.Dispose();
			graphSync?.Dispose();
			if (localizer)
			{
				localizer.Map.Evicted -= graph.OnEvicted;
				localizer.Map.Cleared -= graph.Clear;
				localizer.Map.Cleared -= joinPool.Clear;
				localizer.KeyframeExtracted -= graph.Add;
			}
			graph.Dispose();
			if (localizer) localizer.KeyframeAdded -= OnKeyframeAdded;
			debugView?.Dispose();
			if (EnvScanner.Instance != null) EnvScanner.Instance.Cleared -= ClearMap;
			alignment.PhaseChanged -= OnPhaseChanged;
			alignment.FrameAbandoned -= ClearScan;
			if (Instance == this) Instance = null;
		}

		/// <summary>Drops the map, its sites and track: the frame they were built in is gone (the scan cleared, or the space's frame changed).</summary>
		public void ClearMap()
		{
			if (localizer.Map.Count > 0)
				Debug.Log($"{LogTag} map cleared ({localizer.Quality}): its frame is gone");
			localizer.Map.Clear();
			driftSites.Clear();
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

		private void OnPhaseChanged(Phase phase)
		{
			// searching means this world is not canon, whatever the map was built in
			if (phase == Phase.Searching) ClearMap();
			// nothing more goes into the graph until a fresh match says where this tracking is
			if (phase == Phase.Relocalizing) graph.DropWaiting();
			if (phase != Phase.Aligned) watch.End();
			gate.Clear();
			relocalizingAgainstAGuess &= phase == Phase.Relocalizing;
			unfamiliarPlace.BeginLooking(Time.unscaledTime, relocalizingAgainstAGuess);
			// frames from the search go on being solved with those after a rough alignment
			if (phase != Phase.Aligned) joinPool.Clear();
			alignmentIsRough = false;
			hints.Clear();
		}

		// ---- asking ------------------------------------------------------------

		private void Update()
		{
			DriftModel drift = Colocator.Instance != null ? Colocator.Instance.DriftRates : DriftModel.Default;
			track.Model = drift;
			gate.Model = drift;
			// a joiner that took over as the authority is canon now
			if (SyncBus.IsAuthority && watch.Watching) watch.End();
			alignment.Update();
			// a view mapped under a search or a rough alignment would hold the next alignment to where that one put it
			localizer.MappingPaused = IsRunning && (alignment.CurrentPhase == Phase.Searching || alignmentIsRough);
			UpdateStandIn();
			UpdateSessionAnchor();
			UpdateCorrection();
			graph.Update();
			graphSync?.Update();
			FitBehindRawTracking();
			// a headset with no camera has nothing to match the authority's map with
			mapSync?.Update(IsRunning && SeesByCamera);

			if (!queriesEnabled || queryInFlight || Time.unscaledTime < nextQuery || !SeesByCamera || !AppFocus.IsFocused) return;

			// a headset waiting on an alignment runs the networks over fewer frames (while
			// stopped, the pace is whoever else uses the localizer's to set)
			if (IsRunning) localizer.Urgent = alignment.CurrentPhase is Phase.Searching or Phase.Relocalizing;

			if (!NeedsCapture(out Purpose purpose)) return;
			nextQuery = Time.unscaledTime + (purpose is Purpose.Colocate or Purpose.Relocalize ? searchQueryInterval : queryInterval);
			Run(purpose);
		}

		// a frame of its own to capture: colocating, relocalizing, or standing near old views
		// where no new keyframe comes to make a loop query with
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
					return localizer.Map.Count > 0;

				case Phase.Aligned:
					if (watch.Watching && Time.unscaledTime >= nextCheck)
					{
						purpose = Purpose.Check;
						// a rough alignment goes on being checked at the search's pace, confirmed or not
						nextCheck = Time.unscaledTime + (alignmentIsRough ? watchSettings.checkSeconds : watch.CheckSeconds);
						return true;
					}

					purpose = Purpose.Loop;
					if (loopFromKeyframes && Time.unscaledTime - lastKeyframeAt < loopCaptureAfterQuiet) return false;
					if (Time.unscaledTime < nextLoopTargetCheck || !LoopAllowed(track.Current)) return false;
					if (OldViewNear(MainXRRig.Camera.transform.position, track.Current)) return true;
					// a scan of every keyframe: none near now means the head has to move first,
					// so not again every frame
					nextLoopTargetCheck = Time.unscaledTime + LoopTargetRetry;
					return false;

				default:
					purpose = default;
					return false;
			}
		}

		/// <summary>
		/// A new keyframe is a view the map didn't have; near old views from another stretch
		/// of tracking it is also the best loop query there is, and its features are already
		/// extracted. Matched at once, without waiting for a capture.
		/// </summary>
		private void OnKeyframeAdded(VisualKeyframe keyframe)
		{
			lastKeyframeAt = Time.unscaledTime;
			RecordMapped(keyframe);
			if (!loopFromKeyframes || queryInFlight || !LoopAllowed(keyframe.node) || !OldViewNear(keyframe.camera.position, keyframe.node)) return;

			Run(Purpose.Loop, new VisualQuery
			{
				features = keyframe.features,
				intrinsics = keyframe.intrinsics,
				camera = keyframe.camera,
				node = keyframe.node,
				cameraInNode = keyframe.cameraInNode,
				timestampNs = keyframe.timestampNs,
				frame = keyframe.frame,
			});
		}

		// aligned and tracking, and no sooner than the loop interval allows: each query is up to
		// keyframesPerQuery LighterGlue runs on the GPU (a confirming frame is let through at once)
		private bool LoopAllowed(ulong node) =>
			// the graph measures every new view against old ones, at a fraction of a query's networks
			loopClosure && !graphSettings.enabled && IsRunning && alignment.CurrentPhase == Phase.Aligned && Time.unscaledTime >= nextLoop &&
			track.IsTracking && node != 0 && localizer.Map.Count > 0;

		private const float WaitingNoteSeconds = 2f;
		private float nextWaitingNote;

		// why no query is being solved, at most every few seconds
		private void NoteWaiting(string message)
		{
			if (Time.unscaledTime < nextWaitingNote) return;
			nextWaitingNote = Time.unscaledTime + WaitingNoteSeconds;
			log.Outcome(message);
		}

		// a query costs an extraction and LighterGlue runs: only when an old view is near to find
		private bool OldViewNear(Vector3 camera, ulong node) =>
			localizer.HasUntrustedKeyframeNear(camera, node, loopSearchDistance, LoopMinWalkDrift, lockRevisits);

		/// <summary>Localizes <paramref name="query"/>, or the current frame captured when there is none, and considers the result.</summary>
		private async void Run(Purpose purpose, VisualQuery query = null)
		{
			queryInFlight = true;
			if (purpose == Purpose.Loop) nextLoop = Time.unscaledTime + loopInterval;
			try
			{
				Pending p = new()
				{
					purpose = purpose,
					epoch = alignment.FrameEpoch,
					generation = alignment.Generation,
					query = query,
				};

				p.query ??= await localizer.CaptureQueryAsync();
				if (!this) return;
				if (p.query == null)
				{
					// blurred (or no frame yet): try again shortly rather than after a whole interval
					nextQuery = Time.unscaledTime + blurredRetry;
					if (purpose == Purpose.Loop) nextLoop = Time.unscaledTime + blurredRetry;
					if (purpose == Purpose.Check) nextCheck = Time.unscaledTime + blurredRetry;
					if (purpose is Purpose.Colocate or Purpose.Relocalize)
					{
						NoteWaiting($"{purpose}: no sharp frame to match");
						hints.Observe(AlignmentHint.LookSlower, Time.unscaledTime);
					}
					return;
				}

				await Localize(p);
			}
			finally
			{
				queryInFlight = false;
			}
		}

		private async Awaitable Localize(Pending p)
		{
			bool loop = p.purpose == Purpose.Loop;
			IReadOnlyList<VisualQuery> frames;
			LocalizeOptions options;
			if (loop)
			{
				if (!TryLoopOptions(p, out options)) return;
				// with the keyframes just before it: one solve over their baseline
				frames = FramesWith(p.query, loopFrames);
			}
			else
			{
				frames = new[] { p.query };
				// a joiner matching the authority's map is waiting on it: the urgent pace
				options = new LocalizeOptions { urgent = p.purpose == Purpose.Colocate, maxViews = searchViews, skipOwnViews = p.purpose == Purpose.Check };
				bool refining = p.purpose == Purpose.Check && alignmentIsRough;
				if ((p.purpose == Purpose.Colocate || refining) && joinFrames > 1) options.pool = JoinPoolFor(p.epoch);
			}

			VisualLocalizationResult result = await localizer.LocalizeAsync(frames, options);
			if (!this) return;
			LastResult = result;
			p.features = result.inlierPoints;
			if (result.frames > 1) p.frameInliers = result.frameInliers;

			// a loop query finding nothing old in view is the normal case: noted, at most every 10 s
			if (loop && result.keyframesMatched == 0)
			{
				if (Time.unscaledTime >= nextQuietLoopLog)
				{
					nextQuietLoopLog = Time.unscaledTime + 10f;
					log.Outcome($"Loop: nothing to close against: {result.failure} ({localizer.Quality})");
				}

				return;
			}

			if (p.purpose is Purpose.Colocate or Purpose.Relocalize && p.epoch == alignment.FrameEpoch && p.generation == alignment.Generation)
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
			if (alignment.CurrentPhase != Phase.Relocalizing || p.epoch != alignment.FrameEpoch || p.generation != alignment.Generation) return;
			if (!unfamiliarPlace.Add(Time.unscaledTime, p.query.features.Count, result.Success, result.pose.inliers)) return;

			log.Outcome($"Relocalize: this place is not the map's ({result})");
			PlaceUnfamiliar.Invoke();
			if (alignment.CurrentPhase != Phase.Relocalizing) return;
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

		/// <summary>
		/// A loop query's camera where the alignment placed it, matched by projection against
		/// views from another stretch of tracking, looking as far around each landmark as the
		/// drift since the last site is expected to have moved it. False when its segment is gone.
		/// </summary>
		private bool TryLoopOptions(Pending p, out LocalizeOptions options)
		{
			options = default;
			if (p.query.node == 0 || !Landmark.TryCamera(localizer.Anchoring, p.query.node, p.query.cameraInNode, out p.query.camera)) return false;
			options = new LocalizeOptions
			{
				near = p.query.camera, nearDistance = loopSearchDistance, untrustedFrom = p.query.node,
				centerPriorSigma = loopCenterPriorSigma,
				maxMatchFeatures = loopMatchFeatures,
				minMutualToMatch = loopMinMutual,
				maxViewAngle = loopMaxViewAngle,
				guided = true,
				guidedTranslation = ExpectedLoopDrift(p),
				minLoopWalkDrift = LoopMinWalkDrift,
				lockedOnly = lockRevisits,
			};
			return true;
		}

		// ---- deciding ----------------------------------------------------------

		/// <summary>
		/// A solved query: gated, agreed with a second frame (a joiner's first alignment stands on
		/// one, for the watch to confirm or overturn), then applied as the alignment (colocating,
		/// relocalizing) or kept as a site (a loop closure measuring drift).
		/// </summary>
		private void Consider(Pending p, GravityPnPResult pose, ulong anchor, string description)
		{
			if (!IsRunning) return;
			log.About(p.query);

			// the frame the query was captured in has to still be the one aligned against
			if (p.epoch != alignment.FrameEpoch || p.generation != alignment.Generation)
			{
				log.Outcome($"{p.purpose}: discarded, the alignment changed while localizing ({description})");
				return;
			}

			bool loop = p.purpose == Purpose.Loop;
			float3 camera = p.query.camera.position;
			Pose4 correction = new(pose.translation, pose.yaw);
			float reach = MeasurementGate.Reach(pose.cameraCenter, p.features);
			string rejection = gate.Rejection(pose, p.purpose, reach);

			// a joiner's alignment is watched, and what it would share waits: one result is enough to stand
			// on, and a rough one enough to start from
			bool watched = joinOnOneResult && p.purpose == Purpose.Colocate && !SyncBus.IsAuthority;
			bool refining = p.purpose == Purpose.Check && alignmentIsRough;
			// a result that may be rough is held to the rough gate alone: what it says is why a joiner is still waiting
			bool rough = false;
			if ((watched || refining) && rejection != null)
			{
				rejection = gate.Rejection(pose, p.purpose, reach, rough: true);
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
			if (loop) rejection ??= gate.Implausible(correction, camera, WalkedSinceSite(p));

			// a drift measurement maps the camera as its segment's correction placed it onto the
			// map: composed with that correction, it is the whole correction the site needs
			if (loop) correction = correction * track.PlacementOf(p.query.node);
			if (loop && pose.success)
				MeasurementSolved.Invoke(p.query, correction, pose, anchor, rejection);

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
				node = p.query.node, anchor = anchor, camera = camera,
				correction = correction, solve = pose, features = p.features, frameInliers = p.frameInliers,
				spaceInMap = loop ? default : correction * SpaceOf(p.query),
				cameraInSpace = p.query.cameraInTrackingSpace.position,
				forwardInSpace = p.query.cameraInTrackingSpace.forward,
			};

			if (sameOrOther || (p.purpose == Purpose.Check && !alignmentIsRough))
			{
				Check(frame, description);
				return;
			}

			// a check that passed the gate is tighter than the rough alignment it checks: it takes its place
			if (!gate.TryAgree(frame, out MeasurementGate.Agreed agreed, watched || refining || steady))
			{
				log.Outcome($"{p.purpose}: candidate {correction}, {gate.HeldBack ?? "waiting for a second frame to agree"} ({description})");
				// the confirming frame at once, while the old views are still in sight
				nextQuery = Time.unscaledTime;
				if (loop) nextLoop = Time.unscaledTime;
				return;
			}

			if (agreed.alone) description = $"one frame, confident enough alone: {description}";
			if (refining) description = $"{(rough ? "tighter, still rough" : "tight")}, in place of the rough alignment: {description}";
			else if (rough) description = $"rough, until a closer view or the graph refines it: {description}";
			else if (steady && agreed.provisional) description = $"several results in a row at one place: {description}";
			else if (agreed.provisional) description = $"one frame, provisional until another view agrees: {description}";
#if UNITY_EDITOR
			if (!loop && MisalignNextAlignmentForTests != 0)
			{
				Pose4 turn = new(float3.zero, math.radians(MisalignNextAlignmentForTests));
				agreed.correction = new Pose4(agreed.focus - turn.Apply(agreed.focus), turn.yaw) * agreed.correction;
				MisalignNextAlignmentForTests = 0;
			}
#endif
			if (loop) AddSite(p, agreed, pose.yawSigma, anchor, description);
			else ApplyAlignment(p, agreed, anchor, description, rough, pose.translationSigma);
		}

		private void ApplyAlignment(Pending p, in MeasurementGate.Agreed agreed, ulong anchor, string description, bool rough, float sigma)
		{
			if (!IsAvailable)
			{
				log.Outcome($"{p.purpose}: not applied, {agreed.correction} found while the rig or scanner is missing");
				return;
			}

			if (!SyncBus.IsAuthority)
			{
				watch.Begin(agreed.witnesses, agreed.correction * SpaceOf(p.query), track.Path, Time.unscaledTime);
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
		private void Check(MeasurementGate.Frame frame, string description)
		{
			Pose target = alignment.TargetSpacePose;
			AlignmentWatch.Verdict verdict = watch.Add(frame, Pose4.FromPose(target.position, target.rotation), track.Path, out string why);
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
				sessionAnchor.UpdateMaker(phase == Phase.Aligned && head, alignment.Generation, levelAtHead);
				return;
			}

			sessionAnchor.UpdateJoiner(phase == Phase.Searching || !SeesByCamera);
			if (phase == Phase.Searching && TryGetSessionAnchor(out Pose live, out Pose canon)) AlignToSessionAnchor(live, canon);
		}

		// ---- an authority with no rig -----------------------------------------------

		private static bool HasNoFrameOfItsOwn => MainXRRig.Instance == null;

		/// <summary>The headset the authority named to stand in for it, if it named one.</summary>
		public FrameStandIn.Assignment StandIn => standIn.Current;

		/// <summary>This headset is the one standing in for an authority with no rig.</summary>
		public bool StandsInForAuthority => standIn.IsThisHeadset;

		/// <summary>Whoever owns the map is about to restore a saved one: until it has, no headset's frame is taken in its place.</summary>
		public bool SavedMapIsLoading { get; set; }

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
					ClearMap();
					ClearScan();
				}

				standIn.Assign(chosen, mapSync.Epoch);
				return;
			}

			FrameStandIn.Assignment named = standIn.Current;
			bool nothingToAlignTo = standIn.IsThisHeadset && alignment.CurrentPhase == Phase.Searching && SeesByCamera &&
			                        mapSync.HasHostMap && mapSync.HostEpoch == named.mapEpoch && localizer.Map.Count == 0;
			if (!nothingToAlignTo) return;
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
			return shareSessionAnchor && SyncBus.Active && !SyncBus.IsAuthority && IsAvailable && sessionAnchor.TryGetTracked(out live, out canon);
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
			anchorFollowedIn = -1;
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

		/// <summary>
		/// A headset with no camera measures no drift: it stays on the session anchor, where the
		/// runtime tracks it, or where it last did.
		/// </summary>
		private bool TryFollowSessionAnchor(List<ColocationConstraint> results)
		{
			if (SeesByCamera) return false;
			Transform space = MainXRRig.TrackingSpace;
			if (TryGetSessionAnchor(out Pose live, out Pose canon))
			{
				anchorInSpace = new Pose(space.InverseTransformPoint(live.position), Quaternion.Inverse(space.rotation) * live.rotation);
				anchorCanon = canon;
				anchorFollowedIn = alignment.Generation;
			}
			else if (anchorFollowedIn != alignment.Generation) return false;

			results.Add(new ColocationConstraint(
				new Pose(space.TransformPoint(anchorInSpace.position), space.rotation * anchorInSpace.rotation), anchorCanon, hasReliableRotation: true));
			return true;
		}

		private static Pose4 SpaceOf(VisualQuery query) => Pose4.FromPose(query.trackingSpace.position, query.trackingSpace.rotation);

		private void AddSite(Pending p, in MeasurementGate.Agreed agreed, float yawSigma, ulong anchor, string description)
		{
			// a revisit of views this headset's tracking didn't make is a cross-link
			bool crossLink = !track.IsOwn(anchor);
			float3 camera = p.query.camera.position;

			ConstraintSites.Site site = driftSites.Add(agreed, camera, yawSigma, track.Path, Time.realtimeSinceStartup, crossLink, anchor);
			graph.AddMeasurement(p.query.node, anchor, agreed.correction, agreed.focus, site.Latest.sigmaTranslation, site.Latest.sigmaYaw);
			nextLoop = Time.unscaledTime + loopCooldown;
			log.Outcome($"{p.purpose}{(crossLink ? " (cross-link)" : "")}: site {site.id} ({site.measurements} measurements, {site.features?.Length ?? 0} features, {Sites.Count} sites) now {agreed.correction} ({description})");
			log.SiteLap(site, crossLink, alignment.SiteCorrection, Sites.Count);
			SiteMeasured.Invoke(site);
		}

		/// <summary>How far off a revisit's camera prior may be, meters: the drift allowance for the path since the latest site, over a floor.</summary>
		private float ExpectedLoopDrift(Pending p) => loopSearchFloor + track.Model.PositionAllowance(WalkedSinceSite(p));

		private float LoopMinWalkDrift => track.Model.PositionSigma(loopMinWalk);

		private float WalkedSinceSite(Pending p) => Sites.PathSinceLatest(track.PathOf(p.query.node), track.PathOf(p.query.node));

		/// <summary>
		/// The latest frame with the newest keyframes of its stretch of tracking taken within
		/// the window before it, up to <paramref name="count"/> frames in all, newest first:
		/// each camera placed as the latest frame's correction places it rather than its own
		/// segment's, so all share one query world and one solve.
		/// </summary>
		private List<VisualQuery> FramesWith(VisualQuery latest, int count)
		{
			List<VisualQuery> frames = new() { latest };
			if (count <= 1 || latest.node == 0) return frames;

			Pose4 placement = track.PlacementOf(latest.node);
			long oldest = latest.timestampNs - (long)(loopFrameWindow * 1e9);
			List<VisualKeyframe> recent = new();
			foreach (VisualKeyframe k in localizer.Map.Keyframes)
			{
				if (k.node == 0 || k.timestampNs >= latest.timestampNs || k.timestampNs < oldest) continue;
				if (track.WalkDrift(k.node, latest.node) > localizer.TrustDrift) continue;
				recent.Add(k);
			}

			recent.Sort((a, b) => b.timestampNs.CompareTo(a.timestampNs));
			foreach (VisualKeyframe k in recent)
			{
				if (frames.Count >= count) break;
				Pose camera = placement.Apply(track.CorrectionOf(k.node).Inverse.Apply(k.cameraInNode));
				frames.Add(new VisualQuery
				{
					features = k.features,
					intrinsics = k.intrinsics,
					camera = camera,
					node = k.node,
					cameraInNode = k.cameraInNode,
					timestampNs = k.timestampNs,
					frame = k.frame,
				});
			}

			return frames;
		}

		// ---- correcting --------------------------------------------------------

		/// <summary>
		/// A new alignment or a recenter leaves every site's correction describing a frame that
		/// is gone; the track follows the head and the correction in force.
		/// </summary>
		private void UpdateCorrection()
		{
			if (sitesGeneration != alignment.Generation || sitesEpoch != alignment.FrameEpoch)
			{
				driftSites.Clear();
				sitesGeneration = alignment.Generation;
				sitesEpoch = alignment.FrameEpoch;
			}

			track.Update(alignment);
		}

		/// <summary>
		/// The colocator fit the sites and moved the rig there: the correction the sites call
		/// for is where the tracking space now stands against the found alignment, the one
		/// keyframes are placed with. Without sites the fit only holds the alignment's own
		/// constraint, which already carries the correction
		/// </summary>
		private void OnFitted(Pose space)
		{
			if (ShowRawTracking || !IsRunning || alignment.CurrentPhase != Phase.Aligned || (Sites.Count == 0 && !graph.HasConstraints)) return;
			SetCorrectionFrom(space);
		}

		private void SetCorrectionFrom(Pose space)
		{
			Pose canon = alignment.CanonSpacePose;
			alignment.SiteCorrection = Pose4.FromMatrix(Matrix4x4.TRS(space.position, space.rotation, Vector3.one) *
				Matrix4x4.TRS(canon.position, canon.rotation, Vector3.one).inverse);
		}

		// the colocator holds the rig on raw tracking and fits nothing: the fit the sites call for, run here
		private void FitBehindRawTracking()
		{
			if (!ShowRawTracking || alignment.CurrentPhase != Phase.Aligned || (Sites.Count == 0 && !graph.HasConstraints) || !IsAvailable || Colocator.Instance == null) return;
			rawConstraints.Clear();
			AddDriftConstraints(rawConstraints);
			if (!rawFit.TryEvaluate(rawConstraints, Colocator.Instance.Drift, out Pose delta)) return;
			Transform space = MainXRRig.TrackingSpace;
			SetCorrectionFrom(new Pose(delta.position + delta.rotation * space.position, delta.rotation * space.rotation));
		}

		// ---- constraints -------------------------------------------------------

		// a keyframe where this session's map had none near yet stands as a measurement
		private void RecordMapped(VisualKeyframe keyframe)
		{
			if (!IsRunning || alignment.CurrentPhase != Phase.Aligned || keyframe.node == 0 || !track.IsTracking) return;
			driftSites.RecordMapped(keyframe.camera.position, track.CorrectionOf(keyframe.node), track.PathOf(keyframe.node), Time.realtimeSinceStartup);
		}

		/// <summary>One constraint per site and one from the graph once there are any; the found alignment's own until then.</summary>
		public void GetColocationConstraints(List<ColocationConstraint> results)
		{
			if (alignment.CurrentPhase != Phase.Aligned || !IsAvailable) return;
			if (ShowRawTracking) alignment.AddUncorrectedConstraint(results);
			else if (TryFollowSessionAnchor(results)) return;
			else if (Sites.Count == 0 && !graph.HasConstraints) alignment.AddConstraint(results);
			else AddDriftConstraints(results);
		}

		private void AddDriftConstraints(List<ColocationConstraint> results)
		{
			Matrix4x4 worldFromPlaced = WorldFromPlaced;
			driftSites.AddConstraints(results, worldFromPlaced);
			if (graph.TryTipConstraint(worldFromPlaced, out ColocationConstraint tip)) results.Add(tip);
		}

		/// <summary>Where this session first mapped each place and the correction it was mapped with, for diagnosis.</summary>
		public IReadOnlyList<ConstraintSites.Measurement> MappedPlaces => driftSites.Mapped;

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
			if (!AnaglyphDebugging.DebugMode || MainXRRig.Instance == null || !MainXRRig.Camera || alignment.CurrentPhase != Phase.Aligned) return;
			driftSites.DrawDebug(WorldFromPlaced);
			debugView.Draw(MainXRRig.Camera.transform.position);
		}
	}

	/// <summary>Answers whether this device reaches the internet right now.</summary>
	public interface IInternetAccess
	{
		bool HasInternet { get; }
	}
}
