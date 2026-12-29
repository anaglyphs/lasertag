using System;
using System.Collections.Generic;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.DepthKit.EnvScanning.Registration;
using Anaglyph.XR.VisualLocalization;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.SharedSpaces
{
	/// <summary>
	/// Names for a knot on every headset: its owner, a token a headset picks for each map it
	/// starts, and its place along that owner's walk. As a node, a knot of another headset's, or
	/// of a saved map's walks, hangs the views and landmarks that came from it. Key 0 is no knot.
	/// </summary>
	public static class KnotKeys
	{
		private const ulong OtherBit = 1UL << 63;

		public static ulong Make(uint owner, uint index) => ((ulong)owner << 32) | index;
		public static uint Owner(ulong key) => (uint)(key >> 32);
		public static ulong Node(ulong key) => key | OtherBit;
		public static ulong Key(ulong node) => node & ~OtherBit;
	}

	/// <summary>
	/// Corrects the map itself, across every headset. Raw tracking walks a place a little
	/// differently each lap. Each
	/// new view is matched against every earlier pass of its place, this headset's and everyone's
	/// it holds, the nearby views of a pass pooled in one solve (<see cref="KeyframeEdgeJob"/>),
	/// so that view ties those passes to each other, and a graph over everyone's tracks
	/// (<see cref="KeyframeGraphSolveJob"/>) averages the walks: every segment's node, and with it
	/// its keyframes and landmarks, moves to where the laps agree. The
	/// scan doesn't follow: it stays where it was integrated.
	///
	/// There is one graph, and everyone holds all of it: a saved map carries its knots and edges
	/// and goes on moving, and every headset contributes knots and edges through the authority, the
	/// only one to solve (<see cref="KeyframeGraphSync"/>), so anyone can take over from it. A track
	/// only starts once it has been aligned against the graph, and that alignment is what ties it
	/// on (<see cref="LinkNextTrack"/>): no walk is ever left in a piece of its own. Offline, this
	/// headset is the authority.
	///
	/// Raw tracking of two passes, or of two headsets, can lie metres apart in height and a degree
	/// or two in yaw after a few hundred metres, so a pair is searched around where the solved
	/// graph puts the newer view's tracking relative to the older pass's, not around the two raw
	/// frames agreeing (<see cref="PriorToOlder"/>).
	///
	/// All of it runs at a walking pace on one worker: one new view against one pass at a time, a few a
	/// second, and one Gauss-Newton step a frame every few seconds, none of it while nothing new
	/// has come.
	/// </summary>
	public sealed class KeyframeGraph : IDisposable
	{
		[Serializable]
		public sealed class Settings
		{
			public bool enabled = true;
			[Tooltip("Meters of walk one transform of raw tracking covers: drift in less is lost in the matches' noise")]
			public float knotSpacing = 2f;

			[Header("Matching")]
			[Tooltip("Of an older pass's pooled views' landmarks, how many must fall in the new view's image for the pass to be tried")]
			public int minOverlap = 50;
			[Tooltip("Earlier passes of its place a new keyframe is matched against, each giving one edge: a graph learns from other laps, not from more of one")]
			public int passesPerKeyframe = 6;
			[Tooltip("Keyframes kept waiting for their pairs, newest first: at a run, more come than can be matched")]
			public int maxWaiting = 16;
			[Tooltip("Views of a pass pooled in one solve, the likeliest first: the solve stands on what the pass saw, not on what one view of it saw")]
			public int viewsPerPass = 6;
			[Tooltip("Seconds of capture time counted as one pass")]
			public float passSeconds = 15f;
			[Tooltip("Solves of a new view against a pass a second, at most: each is a few milliseconds on a worker")]
			public float pairsPerSecond = 12f;
			[Tooltip("Views farther apart than this (m) aren't tried: on device this holds 90% of what matches, half of it past 2.5 m")]
			public float pairDistance = 6f;
			[Tooltip("Views turned further apart than this (°) aren't tried. 180 tries every heading: replay 2026-11-07 gained 0.6 cm for 36% more tries, the overlap gate doing the filtering")]
			public float pairAngle = 180f;
			[Tooltip("Meters walked, at least, between two views of a pair: nearer than this, they are one stretch of tracking")]
			public float pairMinWalk = 10f;
			public int minInliers = 20;
			public float maxYawSigmaDegrees = 1f;
			[Tooltip("In an edge's last refinements a ray's pull falls off past this many pixel sigmas of error (Geman-McClure), so near misses among the inliers stop steering it; 0 weighs every inlier alike")]
			public float edgeRobustSigmas = 1.5f;
			[Tooltip("Each ray's residual carries its landmark's range sigma as covariance and is weighed by a Geman-McClure kernel graduated from convex down to this inlier bound in sigmas (GNC); 0 keeps the hard gates. Replay 2026-11-06: 3 beat 0 on four of five recordings, 19.1 to 18.3 cm")]
			public float edgeGncSigmas = 3f;
			[Tooltip("Lowest inverse depth a landmark can have and count as ranged, 1/m")]
			public float minInverseDepth = 0.005f;
			[Tooltip("Largest share of its inverse depth a landmark's sigma can be and count as ranged")]
			public float maxDepthSigmaShare = 0.35f;
			[Tooltip("Features' localization noise, pixels")]
			public float pixelSigma = 1.5f;

			[Header("Solving")]
			[Tooltip("Seconds between solves, at least: the newest view's edges reach the rig this soon (replay 2026-11-05: 0.5 s beat 2 s on every recording)")]
			public float solveInterval = 0.5f;
			[Tooltip("Seconds between solves, at least, per second the last solve took: it keeps a long session's growing solve to this share of a worker")]
			public float solveCostMultiple = 10f;
			[Tooltip("Edges to wait for before solving again")]
			public int minNewEdges = 1;
			[Tooltip("Knots the solve holds apart at most: past this the older half is solved in groups. A step's cost grows with the cube of this")]
			public int maxSolveKnots = 500;
			[Tooltip("Gauss-Newton steps a solve takes at most, one a frame")]
			public int iterations = 3;
			[Tooltip("How far an edge is from the truth along its line of sight, as a share of how far away its matched points are, times its inliers: landmark depth errors land here")]
			public float edgeAlongSpread = 0.55f;
			[Tooltip("How far an edge is from the truth across its line of sight, as a share of how far away its matched points are, times the square root of its inliers")]
			public float edgeAcrossSpread = 0.055f;
			[Tooltip("Likewise in height")]
			public float edgeHeightSpread = 0.04f;
			[Tooltip("The least an edge can be off along any axis however many inliers it has, meters: the error all of a view's landmarks share")]
			public float edgeSigmaFloor = 0.02f;
			[Tooltip("How far an edge's yaw is off, degrees, across the square root of its inliers")]
			public float edgeYawSpread = 20f;
			[Tooltip("The least an edge's yaw can be off, degrees")]
			public float edgeYawFloorDegrees = 0.3f;
			[Tooltip("How far a tie made other than by a pair of views is off, meters")]
			public float edgeSigma = 0.04f;
			[Tooltip("Likewise in yaw, degrees")]
			public float edgeYawSigmaDegrees = 1.5f;
			[Tooltip("How fast the solve lets tracking wander between knots, meters per √meter along each axis: what long walks measured on device")]
			public float driftRate = 0.012f;
			[Tooltip("Likewise in yaw, degrees per √meter")]
			public float driftYawRateDegrees = 0.05f;
			[Tooltip("Sigmas past which an edge's pull stops growing")]
			public float huber = 0.5f;
			public int maxEdges = 8192;
			[Tooltip("How well a solve is taken to place this headset's tracking, meters: as the constraint the rig follows")]
			public float tipSigma = 0.05f;
			[Tooltip("Likewise in yaw, degrees")]
			public float tipYawSigmaDegrees = 0.15f;
		}

		private struct RangedFeature
		{
			public int feature, landmark;
			public float3 point, doubt;
		}

		private struct OlderView
		{
			public RangedFeature[] rows;
			public int count, depthRevision;
			public bool refreshBeforeOverlap;
		}

		// the views of one earlier pass of the new view's place, pooled in one solve
		private sealed class OlderPass
		{
			public readonly List<VisualKeyframe> views = new();
			public int overlap;
		}

		private readonly Settings settings;
		private readonly VisualLocalizer localizer;
		private readonly TrackAnchoring track;

		private NativeList<KeyframeGraphKnot> knots = new(256, Allocator.Persistent);
		// parallel to knots
		private NativeList<double4> state = new(256, Allocator.Persistent);
		private NativeList<KeyframeEdge> edges = new(1024, Allocator.Persistent);
		// parallel to knots
		private readonly List<ulong> keys = new();
		// parallel to knots: which unbroken stretch of tracking each is on, whose raw frame its views' landmarks share
		private readonly List<int> walkOfKnot = new();
		private int nextWalk;
		private readonly Dictionary<ulong, int> knotByKey = new();
		private readonly Dictionary<long, int> knotByPlace = new();
		private int lastKnotGeneration = -1, lastOwnKnot = -1, tipGeneration = -1;
		private uint nextOwnIndex;
		// the latest of this headset's knots a solve has placed, and whether it measured anything of this headset's to do so
		private int tipKnot = -1;
		private bool ownEdgesSolved;
		// where this headset places its own newest knots itself, between the solves everyone shares: only its rig goes by it
		private const int LocallyPlacedKnots = 6, MostOwnUntoldEdges = 64;
		private readonly List<int> tipWindow = new(LocallyPlacedKnots);
		private readonly List<int> tipEdgeIndices = new(64);
		private readonly Dictionary<int, int> tipIndex = new(64);
		private NativeList<KeyframeGraphKnot> placedKnots = new(64, Allocator.Persistent);
		private NativeList<double4> placedState = new(64, Allocator.Persistent);
		private NativeList<KeyframeEdge> placedEdges = new(64, Allocator.Persistent);
		private NativeList<KeyframeEdgeWeight> placedWeights = new(64, Allocator.Persistent);
		private NativeArray<double> tipStep = new(1, Allocator.Persistent);
		private int localTipKnot = -1, localTipGeneration = -1;
		private double4 localTip;
		// edges have come since the tip was last placed
		private bool tipIsStale;
		// where the authority's solves have knots this headset has yet to hear of. It outlives Clear:
		// a joiner's map is cleared as the authority's starts to arrive, and its graph comes last
		private readonly Dictionary<ulong, float4> solvedAhead = new();
		// this headset's edges the authority has yet to tell everyone of
		private readonly List<EdgeMessage> ownUntoldEdges = new();
		private readonly HashSet<uint> forgottenOwners = new();
		// the alignment the next track starts from, to tie it to the graph with
		private ulong linkKey;
		private KeyframeEdge linkEdge;

		// for the authority: what it has yet to tell everyone, and edges naming knots not come yet
		private readonly List<float4> sentPoses = new();
		private readonly List<PoseMessage> solvedPoses = new();
		private readonly List<EdgeMessage> waitingEdges = new();
		// what it has yet to pass on: to everyone from the authority, to the authority from anyone else
		private readonly List<KnotMessage> knotsToSend = new();
		private readonly List<EdgeMessage> edgesToSend = new();

		private readonly List<(VisualKeyframe keyframe, float at)> waiting = new();
		private readonly Dictionary<VisualKeyframe, OlderView> olderViews = new();
		private readonly RangedFeature[] gatheredRows = new RangedFeature[XFeatExtractor.MaxKeypoints];
		private readonly List<(float likeness, VisualKeyframe keyframe)> candidates = new();
		private readonly Dictionary<long, OlderPass> passByKey = new();
		private readonly Queue<OlderPass> pendingPasses = new();
		private readonly List<VisualKeyframe> selectedViews = new();
		private int nextView;
		private VisualKeyframe newerCamera;
		private readonly List<OlderPass> passes = new();
		private readonly Stack<OlderPass> sparePasses = new();
		private readonly HashSet<int> pooledLandmarks = new();
		private readonly Dictionary<ulong, int> inliersOfKey = new();

		// one pass at a time: the newer view's side stays for all of its passes
		private NativeArray<half> descriptorsA, descriptorsB;
		private NativeArray<float3> pointsA, raysB, raysBToOlder, depthAxisA;
		// B's raw frame as the graph puts it in the scheduled pass's raw frame
		private Pose4 priorToOlder;
		private NativeArray<KeyframeEdge> edgeResult = new(1, Allocator.Persistent);
		private NativeArray<int> inliersOfA;
		// per row of A
		private readonly int[] landmarkOfRow = new int[XFeatExtractor.MaxKeypoints];
		private readonly ulong[] keyOfRow = new ulong[XFeatExtractor.MaxKeypoints];
		private JobHandle edgeHandle;
		private bool edgeInFlight;
		private int countB;
		private float newerAt;
		private ulong keyA, keyB;
		private float3 centerB;
		private quaternion rotationB;
		private float angularSigma;
		private uint seed = 1;
		private float nextPair;

		private NativeList<KeyframeGraphKnot> solveKnots = new(Allocator.Persistent);
		private NativeList<KeyframeEdge> solveEdges = new(Allocator.Persistent);
		private NativeList<KeyframeEdgeWeight> solveWeights = new(Allocator.Persistent);
		private NativeList<double4> solveState = new(Allocator.Persistent);
		private NativeArray<double> largestStep = new(1, Allocator.Persistent);
		private JobHandle solveHandle;
		private bool solving;
		private int solveIteration, solveKnotCount, solveGroupCount;
		private NativeList<int> groupOf = new(Allocator.Persistent);
		private NativeList<int> groupFirst = new(Allocator.Persistent);
		private int[] groupSize = Array.Empty<int>();
		private double4[] groupWas = Array.Empty<double4>();
		private bool discardSolve;
		private int edgesSinceSolve;
		public const int NewerFeatures = 512;
		// by KeyframeEdgeJob's reason, negated
		private readonly int[] pairsLost = new int[6];
		private float edgeLagSum, pairSeconds, pairBegan;
		private int edgeLagCount;
		private float nextSolve, solveBegan;

		/// <summary>This headset's name for the knots and views of its current map.</summary>
		public uint Owner { get; private set; }

		public int KnotCount => knots.Length;
		/// <summary>Changes to the knots, edges and solved poses included in a saved graph.</summary>
		public int Revision { get; private set; }
		public int EdgeCount => edges.Length;
		public int PairsTried { get; private set; }
		public int Solves { get; private set; }
		/// <summary>Seconds the last solve took, from its first step to its last, frames included.</summary>
		public float LastSolveSeconds { get; private set; }
		/// <summary>How far the last solve moved the map at most, meters at its knots.</summary>
		public float LastSolveMoved { get; private set; }

		public string Summary => $"{KnotCount} knots, {EdgeCount} edges from {PairsTried} pairs ({pairsLost[1]} few matches, {pairsLost[2]} no consensus, {pairsLost[3]} lost, {pairsLost[4]} loose yaw, {pairsLost[5]} bounds; {(edgeLagCount > 0 ? edgeLagSum / edgeLagCount : 0):F1} s to an edge, {(PairsTried > 0 ? pairSeconds / PairsTried * 1000 : 0):F1} ms a pair), {Solves} solves (last {LastSolveSeconds * 1000:F0} ms, moved {LastSolveMoved * 100:F1} cm)";

		/// <summary>In debug mode: a landmark one of this headset's views just matched in an older view.</summary>
		public event Action<int> LandmarkMatched = delegate { };

		public KeyframeGraph(Settings settings, VisualLocalizer localizer, TrackAnchoring track)
		{
			this.settings = settings;
			this.localizer = localizer;
			this.track = track;
			Owner = NewOwner();
			const int d = FeatureSet.DescriptorSize, rows = XFeatExtractor.MaxKeypoints;
			descriptorsA = new NativeArray<half>(rows * d, Allocator.Persistent);
			descriptorsB = new NativeArray<half>(rows * d, Allocator.Persistent);
			pointsA = new NativeArray<float3>(rows, Allocator.Persistent);
			raysB = new NativeArray<float3>(rows, Allocator.Persistent);
			raysBToOlder = new NativeArray<float3>(rows, Allocator.Persistent);
			depthAxisA = new NativeArray<float3>(rows, Allocator.Persistent);
			inliersOfA = new NativeArray<int>(rows, Allocator.Persistent);
		}

		public void Dispose()
		{
			edgeHandle.Complete();
			solveHandle.Complete();
			knots.Dispose();
			state.Dispose();
			edges.Dispose();
			descriptorsA.Dispose();
			descriptorsB.Dispose();
			pointsA.Dispose();
			raysB.Dispose();
			raysBToOlder.Dispose();
			depthAxisA.Dispose();
			inliersOfA.Dispose();
			edgeResult.Dispose();
			largestStep.Dispose();
			placedKnots.Dispose();
			placedState.Dispose();
			placedEdges.Dispose();
			placedWeights.Dispose();
			tipStep.Dispose();
			solveKnots.Dispose();
			solveEdges.Dispose();
			solveWeights.Dispose();
			solveState.Dispose();
			groupOf.Dispose();
			groupFirst.Dispose();
		}

		private static uint NewOwner() => (uint)new System.Random().Next(1, int.MaxValue);

		/// <summary>Everything measured so far is gone with the map it was measured on; the track's nodes go back to where they were placed.</summary>
		public void Clear()
		{
			Revision++;
			edgeHandle.Complete();
			solveHandle.Complete();
			edgeInFlight = false;
			solving = false;
			knots.Clear();
			state.Clear();
			edges.Clear();
			keys.Clear();
			walkOfKnot.Clear();
			knotByKey.Clear();
			knotByPlace.Clear();
			lastKnotGeneration = lastOwnKnot = tipKnot = localTipKnot = -1;
			tipWindow.Clear();
			tipEdgeIndices.Clear();
			ownUntoldEdges.Clear();
			ownEdgesSolved = false;
			linkKey = 0;
			foundsFrame = false;
			nextOwnIndex = 0;
			sentPoses.Clear();
			solvedPoses.Clear();
			waitingEdges.Clear();
			knotsToSend.Clear();
			edgesToSend.Clear();
			Owner = NewOwner();
			localizer.Map.LocalOwner = Owner;
			waiting.Clear();
			olderViews.Clear();
			ClearPasses();
			edgesSinceSolve = 0;
			nextPair = nextSolve = 0;
			tipIsStale = false;
			track.ForgetKnots();
		}

		/// <summary>The session whose authority solved them is over: what it told of knots that never came is dropped.</summary>
		public void ForgetSolvedAhead() => solvedAhead.Clear();

		/// <summary>Whether a headset's knots and edges have been taken back: anything still on its way from it is ignored.</summary>
		public bool IsForgotten(uint owner) => forgottenOwners.Contains(owner);

		/// <summary>
		/// A headset's alignment turned out wrong: every edge touching its knots goes, and the graph
		/// solves again without them. The knots stay behind, fixed and tied to nothing, since
		/// everything holds knots by index; they aren't sent to anyone again.
		/// </summary>
		public void Forget(uint owner)
		{
			if (owner == Owner || !forgottenOwners.Add(owner)) return;
			Revision++;
			solveHandle.Complete();
			solving = false;

			bool ByForgotten(ulong key) => KnotKeys.Owner(key) == owner;
			for (int k = 0; k < knots.Length; k++)
			{
				if (!ByForgotten(keys[k])) continue;
				KeyframeGraphKnot knot = knots[k];
				knot.isFixed = true;
				knots[k] = knot;
			}

			for (int e = edges.Length - 1; e >= 0; e--)
				if (ByForgotten(keys[edges[e].knotA]) || ByForgotten(keys[edges[e].knotB]))
					edges.RemoveAtSwapBack(e);

			// Swap-back removals change the surviving edges' indices.
			tipEdgeIndices.Clear();
			for (int i = 0; i < edges.Length; i++)
				if (TouchesTip(edges[i])) tipEdgeIndices.Add(i);
			ownUntoldEdges.RemoveAll(e => ByForgotten(e.keyA) || ByForgotten(e.keyB));
			tipIsStale = true;

			if (ByForgotten(keyB)) ClearPasses();
			waitingEdges.RemoveAll(e => ByForgotten(e.keyA) || ByForgotten(e.keyB));
			edgesToSend.RemoveAll(e => ByForgotten(e.keyA) || ByForgotten(e.keyB));
			knotsToSend.RemoveAll(k => ByForgotten(k.key));
			edgesSinceSolve += math.max(settings.minNewEdges, 1);
		}

		/// <summary>A new keyframe: matched against older views, the newest first.</summary>
		public void Add(VisualKeyframe keyframe)
		{
			if (settings.enabled && keyframe.node != 0) Enqueue(keyframe);
		}

		/// <summary>Another headset's view, just received: what this headset hasn't shared is matched against it here, since its owner can't.</summary>
		public void AddReceived(VisualKeyframe keyframe)
		{
			if (settings.enabled) Enqueue(keyframe);
		}

		private void Enqueue(VisualKeyframe keyframe)
		{
			if (waiting.Count >= math.max(settings.maxWaiting, 1)) waiting.RemoveAt(0);
			waiting.Add((keyframe, Time.unscaledTime));
		}

		public void OnEvicted(VisualKeyframe keyframe)
		{
			olderViews.Remove(keyframe);
			if (keyframe == newerCamera) ClearPasses();
			foreach (OlderPass pass in passes) pass.views.Remove(keyframe);
			if (selectedViews.Contains(keyframe))
			{
				// A partially scored pass needs a fresh overlap total after an eviction.
				pendingPasses.Peek().overlap = 0;
				selectedViews.Clear();
				nextView = 0;
			}

			for (int i = waiting.Count - 1; i >= 0; i--)
				if (waiting[i].keyframe == keyframe) waiting.RemoveAt(i);
		}

		/// <summary>
		/// The knot a new segment belongs to, made when the walk reaches a new one. It starts
		/// where the segment is placed: a frame's tracking moved only by the walk since.
		/// </summary>
		public int KnotFor(int generation, float path, float3 head, Pose4 placement)
		{
			long place = ((long)generation << 32) | (uint)(int)math.floor(path / settings.knotSpacing);
			if (knotByPlace.TryGetValue(place, out int index)) return index;

			bool newTrack = generation != lastKnotGeneration;

			// the frame everything else is held to; any other track starts only tied to the graph:
			// until an alignment does that, this headset's views are its own alone
			bool isRoot = knots.Length == 0 && (SyncBus.IsAuthority || foundsFrame);
			if (newTrack && linkKey == 0 && !isRoot) return -1;
			foundsFrame = false;

			ulong key = KnotKeys.Make(Owner, nextOwnIndex++);
			int previous = lastKnotGeneration == generation ? lastOwnKnot : -1;
			double4 transform = new(placement.translation, placement.yaw);
			index = AddKnot(key, head, path, previous, transform, isRoot);
			knotByPlace[place] = index;
			lastKnotGeneration = generation;
			lastOwnKnot = index;
			AdvanceTip(index, newTrack);
			if (SyncBus.Active)
				knotsToSend.Add(new KnotMessage
				{
					key = key, previous = previous >= 0 ? keys[previous] : 0,
					origin = head, path = path, transform = (float4)transform, isFixed = isRoot ? 1 : 0,
				});

			if (newTrack && linkKey != 0)
			{
				AddEdge(linkKey, key, linkEdge);
				linkKey = 0;
			}

			return index;
		}

		/// <summary>
		/// The alignment just found, which the next track starts from: at <paramref name="focus"/> it
		/// held the new raw frame and the map together, so the new track's first knot is tied to
		/// <paramref name="anchorNode"/>'s, which it was measured against, as a saved or recentered
		/// walk's are to the rest. A new raw frame is the map's own at the time, so it is the identity.
		/// The tie is as loose as the alignment was (<paramref name="sigmaTranslation"/> meters,
		/// <paramref name="sigmaYaw"/> radians), and never tighter than any other tie: a rough
		/// alignment gives way to the first pairs of views.
		/// </summary>
		public void LinkNextTrack(ulong anchorNode, float3 focus, float sigmaTranslation = 0, float sigmaYaw = 0)
		{
			sigmaTranslation = math.max(sigmaTranslation, settings.edgeSigma);
			sigmaYaw = math.max(sigmaYaw, math.radians(settings.edgeYawSigmaDegrees));
			linkKey = 0;
			foundsFrame = false;
			if (!TryKey(anchorNode, out ulong anchor) || !knotByKey.ContainsKey(anchor))
			{
				if (keys.Count == 0) return;
				anchor = keys[0];
			}

			Pose4 world = WorldOfKey(anchor);
			linkKey = anchor;
			linkEdge = new KeyframeEdge
			{
				pointA = world.ApplyInverse(focus),
				pointB = focus,
				yaw = -world.yaw,
				positionInformation = 1f / (sigmaTranslation * sigmaTranslation),
				yawInformation = 1f / (sigmaYaw * sigmaYaw),
				inliers = LinkInliers,
			};
		}

		/// <summary>
		/// The next track starts a frame no one else holds, standing in for an authority that has
		/// none: with no knots yet, its first is the one everything else is held to. With knots held,
		/// it is tied to the first of them as the raw frame stands at <paramref name="focus"/>.
		/// </summary>
		public void FoundNextTrack(float3 focus)
		{
			LinkNextTrack(0, focus);
			foundsFrame = linkKey == 0;
		}

		private bool foundsFrame;

		private const int LinkInliers = -1;
		// at or below this, an edge is no pair of views' and carries its own information: a link
		private const int MeasuredTie = 1;

		/// <summary>Tracking is lost or recentered: what was waiting to be matched is dropped, and nothing more is contributed until a new alignment.</summary>
		public void DropWaiting()
		{
			waiting.Clear();
			ClearPasses();
		}

		private void Recycle(OlderPass pass)
		{
			pass.views.Clear();
			sparePasses.Push(pass);
		}

		private void ClearPasses()
		{
			foreach (OlderPass pass in passes) Recycle(pass);
			passes.Clear();
			while (pendingPasses.TryDequeue(out OlderPass pending)) Recycle(pending);
			selectedViews.Clear();
			nextView = 0;
			newerCamera = null;
			candidates.Clear();
			passByKey.Clear();
		}

		private int AddKnot(ulong key, float3 origin, float path, int previous, double4 transform, bool isFixed)
		{
			Revision++;
			int index = knots.Length;
			knots.Add(new KeyframeGraphKnot { origin = origin, path = path, previous = previous, next = -1, isFixed = isFixed });
			state.Add(transform);
			keys.Add(key);
			walkOfKnot.Add(previous >= 0 ? walkOfKnot[previous] : nextWalk++);
			sentPoses.Add((float4)transform);
			knotByKey[key] = index;
			if (previous >= 0)
			{
				KeyframeGraphKnot before = knots[previous];
				before.next = index;
				knots[previous] = before;
			}

			return index;
		}

		/// <summary>A knot walked elsewhere, or earlier: come from the authority, a headset, or a saved map.</summary>
		public void AddOtherKnot(in KnotMessage knot)
		{
			solvedAhead.Remove(knot.key);
			if (knotByKey.ContainsKey(knot.key) || IsForgotten(KnotKeys.Owner(knot.key))) return;
			int previous = knot.previous != 0 && knotByKey.TryGetValue(knot.previous, out int found) ? found : -1;
			AddKnot(knot.key, knot.origin, knot.path, previous, knot.transform, knot.isFixed != 0);
			track.SetOtherWorld(KnotKeys.Node(knot.key), new Pose4(knot.transform.xyz, knot.transform.w));
			if (SyncBus.IsAuthority && SyncBus.Active) knotsToSend.Add(knot);

			for (int i = waitingEdges.Count - 1; i >= 0; i--)
			{
				EdgeMessage e = waitingEdges[i];
				if (!TryAddSolvable(e.keyA, e.keyB, e.edge)) continue;
				waitingEdges.RemoveAt(i);
				if (SyncBus.IsAuthority && SyncBus.Active) edgesToSend.Add(e);
			}
		}

		/// <summary>An edge any headset has measured. The authority takes it and tells everyone; anyone else sends it there, and holds it when it comes back.</summary>
		public void AddEdge(ulong a, ulong b, in KeyframeEdge edge)
		{
			if (a == b || IsForgotten(KnotKeys.Owner(a)) || IsForgotten(KnotKeys.Owner(b))) return;
			EdgeMessage message = new() { keyA = a, keyB = b, edge = edge };
			bool own = KnotKeys.Owner(a) == Owner || KnotKeys.Owner(b) == Owner;
			if (!SyncBus.IsAuthority)
			{
				edgesToSend.Add(message);
				if (!own) return;
				if (ownUntoldEdges.Count >= MostOwnUntoldEdges) ownUntoldEdges.RemoveAt(0);
				ownUntoldEdges.Add(message);
				tipIsStale = true;
				return;
			}

			if (TryAddSolvable(a, b, edge))
			{
				if (SyncBus.Active) edgesToSend.Add(message);
				if (own) tipIsStale = true;
			}
			// its knots are on their way: everyone's come in order, but not everyone's together
			else if (waitingEdges.Count < settings.maxEdges / 4) waitingEdges.Add(message);
		}

		/// <summary>An edge the authority has told everyone of.</summary>
		public void AddToldEdge(in EdgeMessage message)
		{
			for (int i = 0; i < ownUntoldEdges.Count; i++)
			{
				if (ownUntoldEdges[i].keyA != message.keyA || ownUntoldEdges[i].keyB != message.keyB) continue;
				ownUntoldEdges.RemoveAt(i);
				break;
			}
			if (!TryAddSolvable(message.keyA, message.keyB, message.edge) && waitingEdges.Count < settings.maxEdges / 4)
				waitingEdges.Add(message);
		}

		private bool TryAddSolvable(ulong a, ulong b, in KeyframeEdge edge)
		{
			// nothing to wait for
			if (IsForgotten(KnotKeys.Owner(a)) || IsForgotten(KnotKeys.Owner(b))) return true;
			if (!knotByKey.TryGetValue(a, out int indexA) || !knotByKey.TryGetValue(b, out int indexB)) return false;
			KeyframeEdge e = edge;
			e.knotA = indexA;
			e.knotB = indexB;
			// past capacity one goes at random: what any one pair of views says is said again by others.
			// What ties a track to the graph is said only once
			int slot = edges.Length;
			if (edges.Length > 0 && edges.Length >= settings.maxEdges)
			{
				uint at = seed++ * 2654435761u % (uint)edges.Length;
				int scanned = 0;
				while (edges[(int)at].inliers < 0 && ++scanned < edges.Length) at = (at + 1) % (uint)edges.Length;
				bool onlyTiesLeft = edges[(int)at].inliers < 0;
				// with nothing left to replace, a tie still goes in and a view's edge is dropped
				if (!onlyTiesLeft) slot = (int)at;
				else if (e.inliers >= 0) return true;
			}
			if (slot == edges.Length)
			{
				edges.Add(e);
				if (TouchesTip(e)) tipEdgeIndices.Add(slot);
			}
			else
			{
				edges[slot] = e;
				int i = tipEdgeIndices.BinarySearch(slot);
				if (TouchesTip(e))
				{
					if (i < 0) tipEdgeIndices.Insert(~i, slot);
				}
				else if (i >= 0) tipEdgeIndices.RemoveAt(i);
			}
			edgesSinceSolve++;
			Revision++;
			return true;
		}

		// ---- the whole graph: to a joiner, and to and from a saved map ------------

		private const uint WholeMagic = 0x47524756; // VGRG

		/// <summary>Every knot and edge, as a joiner or a map file holds them.</summary>
		public byte[] Encode(int prefixBytes = 0)
		{
			if (prefixBytes < 0) throw new ArgumentOutOfRangeException(nameof(prefixBytes));
			int knotSize = SyncBytes.Size<KnotMessage>(), edgeSize = SyncBytes.Size<EdgeMessage>();
			int offset = checked(prefixBytes + sizeof(uint) + 2 * sizeof(int));
			int knotsHeld = 0;
			for (int k = 0; k < knots.Length; k++)
				if (!IsForgotten(KnotKeys.Owner(keys[k]))) knotsHeld++;
			byte[] bytes = new byte[checked(offset + knotsHeld * knotSize + edges.Length * edgeSize)];
			SyncBytes.Write(bytes, prefixBytes, WholeMagic);
			SyncBytes.Write(bytes, prefixBytes + sizeof(uint), knotsHeld);
			SyncBytes.Write(bytes, prefixBytes + sizeof(uint) + sizeof(int), edges.Length);
			for (int k = 0; k < knots.Length; k++)
			{
				if (IsForgotten(KnotKeys.Owner(keys[k]))) continue;
				KeyframeGraphKnot knot = knots[k];
				SyncBytes.Write(bytes, offset, new KnotMessage
				{
					key = keys[k], previous = knot.previous >= 0 ? keys[knot.previous] : 0,
					origin = knot.origin, path = knot.path, transform = (float4)state[k], isFixed = knot.isFixed ? 1 : 0,
				});
				offset += knotSize;
			}

			for (int e = 0; e < edges.Length; e++, offset += edgeSize)
			{
				KeyframeEdge edge = edges[e];
				SyncBytes.Write(bytes, offset, new EdgeMessage { keyA = keys[edge.knotA], keyB = keys[edge.knotB], edge = edge });
			}

			return bytes;
		}

		/// <summary>Takes in what <see cref="Encode"/> gave; false when it isn't that.</summary>
		public bool Decode(byte[] bytes, int offset = 0)
		{
			int knotSize = SyncBytes.Size<KnotMessage>(), edgeSize = SyncBytes.Size<EdgeMessage>();
			if (bytes == null || offset < 0 || bytes.Length - offset < sizeof(uint) + 2 * sizeof(int) ||
			    SyncBytes.Read<uint>(bytes, offset) != WholeMagic) return false;
			int knotCount = SyncBytes.Read<int>(bytes, offset + sizeof(uint)), edgeCount = SyncBytes.Read<int>(bytes, offset + sizeof(uint) + sizeof(int));
			offset += sizeof(uint) + 2 * sizeof(int);
			if (knotCount < 0 || edgeCount < 0 || bytes.Length - offset != (long)knotCount * knotSize + (long)edgeCount * edgeSize) return false;
			for (int k = 0; k < knotCount; k++, offset += knotSize)
			{
				KnotMessage knot = SyncBytes.Read<KnotMessage>(bytes, offset);
				// a solve told of since these bytes were made has it somewhere newer
				if (solvedAhead.Remove(knot.key, out float4 solved)) knot.transform = solved;
				AddOtherKnot(knot);
			}
			for (int e = 0; e < edgeCount; e++, offset += edgeSize)
			{
				EdgeMessage message = SyncBytes.Read<EdgeMessage>(bytes, offset);
				TryAddSolvable(message.keyA, message.keyB, message.edge);
			}

			return true;
		}

		/// <summary>What has yet to be passed on: every knot, since the edges that tie them on follow, and at most this many edges.</summary>
		public void TakeToSend(List<KnotMessage> knotsOut, List<EdgeMessage> edgesOut, int maxEdges)
		{
			// the authority tells a knot where its solve has it by now: a solved pose sent before
			// a headset heard of the knot was dropped there, and is not sent again until it moves
			if (SyncBus.IsAuthority)
				for (int i = 0; i < knotsToSend.Count; i++)
				{
					KnotMessage knot = knotsToSend[i];
					if (!knotByKey.TryGetValue(knot.key, out int index)) continue;
					knot.transform = (float4)state[index];
					sentPoses[index] = knot.transform;
					knotsToSend[i] = knot;
				}

			knotsOut.AddRange(knotsToSend);
			knotsToSend.Clear();
			int edgeCount = math.min(edgesToSend.Count, maxEdges);
			for (int i = 0; i < edgeCount; i++) edgesOut.Add(edgesToSend[i]);
			edgesToSend.RemoveRange(0, edgeCount);
		}

		/// <summary>The authority: the knots the latest solve moved, to tell everyone.</summary>
		public void TakeSolvedPoses(List<PoseMessage> posesOut)
		{
			posesOut.AddRange(solvedPoses);
			solvedPoses.Clear();
		}

		/// <summary>Everyone else: where the authority's solve has the knots.</summary>
		public void ApplyPoses(List<PoseMessage> poses)
		{
			bool ownMoved = false;
			foreach (PoseMessage pose in poses)
			{
				bool held = knotByKey.TryGetValue(pose.key, out int index);
				if (held)
				{
					if (math.any((float4)state[index] != pose.transform)) Revision++;
					state[index] = pose.transform;
				}
				else if (!IsForgotten(KnotKeys.Owner(pose.key))) solvedAhead[pose.key] = pose.transform;
				if (KnotKeys.Owner(pose.key) != Owner)
				{
					track.SetOtherWorld(KnotKeys.Node(pose.key), new Pose4(pose.transform.xyz, pose.transform.w));
					continue;
				}

				if (!held) continue;
				ownMoved = true;
				// a knot of an earlier walk says nothing of where this one's tracking is
				if (index > tipKnot && lastOwnKnot >= 0 && walkOfKnot[index] == walkOfKnot[lastOwnKnot])
				{
					tipKnot = index;
					tipGeneration = lastKnotGeneration;
				}
			}

			Solves++;
			if (ownMoved) track.ApplyGraph(this);
			localizer.Map.RefreshPlacement();
			PlaceTipLocally();
		}

		/// <summary>The knot this node is, by the name every headset knows it by.</summary>
		private bool TryKey(ulong node, out ulong key)
		{
			key = 0;
			if (node == 0) return false;
			int knot = track.KnotOf(node);
			if (knot >= 0) key = keys[knot];
			else if (track.IsOwn(node)) return false;
			else key = KnotKeys.Key(node);
			return true;
		}

		/// <summary>The name a node goes by on other headsets.</summary>
		public ulong WireNode(ulong node) => TryKey(node, out ulong key) ? KnotKeys.Node(key) : 0;

		/// <summary>Raw tracking to the map at a node, named as it is on other headsets.</summary>
		public float4 TransformOfWire(ulong node)
		{
			if (knotByKey.TryGetValue(KnotKeys.Key(node), out int index)) return (float4)state[index];
			Pose4 world = track.WorldOf(node);
			return new float4(world.translation, world.yaw);
		}

		/// <summary>
		/// Where the latest solve puts this headset's tracking, as a constraint: the laps of
		/// everyone's map say where it belongs.
		/// False before a solve has measured this headset's knots, or once it has been recentered.
		/// </summary>
		public bool TryTipConstraint(in Matrix4x4 worldFromPlaced, out ColocationConstraint constraint)
		{
			constraint = default;
			if (!settings.enabled || !TryTip(out int tip, out double4 placed)) return false;
			KeyframeGraphKnot knot = knots[tip];
			Pose4 transform = new((float3)placed.xyz, (float)placed.w);
			constraint = new ColocationConstraint(new Pose(worldFromPlaced.MultiplyPoint3x4(knot.origin), worldFromPlaced.rotation),
				new Pose(transform.Apply(knot.origin), transform.Rotation), true,
				settings.tipSigma, math.radians(settings.tipYawSigmaDegrees), knot.path);
			return true;
		}

		// the newest of this headset's knots that is placed, and where: by this headset's own placing when it has one, by the latest solve otherwise
		private bool TryTip(out int knot, out double4 transform)
		{
			knot = -1;
			transform = default;
			bool local = localTipKnot >= 0 && localTipKnot < knots.Length && localTipGeneration == lastKnotGeneration;
			bool solved = tipKnot >= 0 && tipKnot < knots.Length && tipGeneration == lastKnotGeneration;
			if (!local && !solved) return false;
			knot = local ? localTipKnot : tipKnot;
			transform = local ? localTip : state[tipKnot];
			return true;
		}

		private bool TouchesTip(in KeyframeEdge edge) => edge.knotA != edge.knotB &&
			(tipWindow.Contains(edge.knotA) && !knots[edge.knotA].isFixed ||
			 tipWindow.Contains(edge.knotB) && !knots[edge.knotB].isFixed);

		private void AdvanceTip(int knot, bool newTrack)
		{
			if (newTrack)
			{
				tipWindow.Clear();
				tipEdgeIndices.Clear();
			}
			else if (tipWindow.Count == LocallyPlacedKnots)
			{
				tipWindow.RemoveAt(0);
				// No existing edge can name the knot that was just created.
				int kept = 0;
				for (int i = 0; i < tipEdgeIndices.Count; i++)
				{
					int index = tipEdgeIndices[i];
					if (TouchesTip(edges[index])) tipEdgeIndices[kept++] = index;
				}
				tipEdgeIndices.RemoveRange(kept, tipEdgeIndices.Count - kept);
			}

			tipWindow.Add(knot);
		}

		private int IncludeTipKnot(int index, bool fixedNeighbor)
		{
			if (index < 0) return -1;
			if (tipIndex.TryGetValue(index, out int local)) return local;
			local = placedKnots.Length;
			tipIndex.Add(index, local);
			KeyframeGraphKnot knot = knots[index];
			knot.isFixed |= fixedNeighbor;
			knot.previous = fixedNeighbor || knot.previous < 0 ? -1 : tipIndex[knot.previous];
			knot.next = -1;
			placedKnots.Add(knot);
			placedState.Add(state[index]);
			return local;
		}

		/// <summary>
		/// Places this headset's newest knots against everything else as the latest solve left it,
		/// with every edge this headset has measured since, a joiner's before the authority has solved
		/// any of them too. Nothing but the tip changes: the knots everyone shares stay the authority's.
		/// </summary>
		private void PlaceTipLocally()
		{
			using AndroidTrace trace = new("KeyframeGraph.PlaceTipLocally");
			tipIsStale = false;
			localTipKnot = -1;
			if (!settings.enabled || lastOwnKnot < 0) return;

			tipIndex.Clear();
			placedKnots.Clear();
			placedState.Clear();
			placedEdges.Clear();
			placedWeights.Clear();
			// Keep the same free-knot and edge order as the full graph. Only the first
			// predecessor and endpoints of incident edges can constrain this walk.
			IncludeTipKnot(knots[tipWindow[0]].previous, true);
			foreach (int knot in tipWindow) IncludeTipKnot(knot, false);

			bool measured = false;
			EdgeWeighting weighting = new(settings);
			void Take(KeyframeEdge edge)
			{
				placedWeights.Add(weighting.WeightOf(edge, knots[edge.knotB].origin, (float)state[edge.knotB].w));
				edge.knotA = IncludeTipKnot(edge.knotA, true);
				edge.knotB = IncludeTipKnot(edge.knotB, true);
				placedEdges.Add(edge);
				measured |= edge.inliers != LinkInliers;
			}

			foreach (int e in tipEdgeIndices) Take(edges[e]);
			foreach (EdgeMessage untold in ownUntoldEdges)
			{
				if (!knotByKey.TryGetValue(untold.keyA, out int a) || !knotByKey.TryGetValue(untold.keyB, out int b)) continue;
				KeyframeEdge edge = untold.edge;
				edge.knotA = a;
				edge.knotB = b;
				if (TouchesTip(edge)) Take(edge);
			}

			if (!measured) return;
			for (int i = 0; i < math.max(settings.iterations, 1); i++)
			{
				SolveStep(placedKnots.AsArray(), placedEdges.AsArray(), placedWeights.AsArray(), placedState.AsArray(), tipStep).Run();
				if (tipStep[0] <= SettledStep) break;
			}

			localTip = placedState[tipIndex[lastOwnKnot]];
			localTipKnot = lastOwnKnot;
			localTipGeneration = lastKnotGeneration;
		}

		/// <summary>Whether the graph has anything to place this headset's tracking with.</summary>
		public bool HasConstraints => settings.enabled && TryTip(out _, out _);

		private Pose4 WorldOfKey(ulong key)
		{
			if (knotByKey.TryGetValue(key, out int index))
			{
				double4 x = state[index];
				return new Pose4((float3)x.xyz, (float)x.w);
			}

			return track.WorldOf(KnotKeys.Node(key));
		}

#if UNITY_EDITOR
		/// <summary>Every pair tried since a test last took them: own older view, meters and degrees apart, landmarks in frame, A's and B's features, how it came out.</summary>
		public readonly List<string> PairLog = new();
		private string pairNote;

		/// <summary>The graph as it stands, one JSON document, for tests to hold against the simulation's truth.</summary>
		public string ToDebugJson()
		{
			var text = new System.Text.StringBuilder(256 + knots.Length * 96 + edges.Length * 96);
			text.Append("{\"owner\":").Append(Owner).Append(",\"tipKnot\":").Append(tipKnot).Append(",\"knots\":[");
			for (int k = 0; k < knots.Length; k++)
			{
				KeyframeGraphKnot knot = knots[k];
				double4 x = state[k];
				if (k > 0) text.Append(',');
				text.Append(FormattableString.Invariant($"[{KnotKeys.Owner(keys[k])},{knot.path:F3},{knot.origin.x:F4},{knot.origin.y:F4},{knot.origin.z:F4},{x.x:F5},{x.y:F5},{x.z:F5},{x.w:F6},{(knot.isFixed ? 1 : 0)},{knot.previous},{(uint)keys[k]}]"));
			}

			text.Append("],\"edges\":[");
			for (int e = 0; e < edges.Length; e++)
			{
				KeyframeEdge edge = edges[e];
				if (e > 0) text.Append(',');
				text.Append(FormattableString.Invariant($"[{edge.knotA},{edge.knotB},{edge.pointA.x:F4},{edge.pointA.y:F4},{edge.pointA.z:F4},{edge.pointB.x:F4},{edge.pointB.y:F4},{edge.pointB.z:F4},{edge.yaw:F6},{edge.inliers}]"));
			}

			return text.Append("]}").ToString();
		}

		/// <summary>The newest place the solve has this headset's tracking, raw to the map, or false before one.</summary>
		public bool TryTipTransform(out float4 transform)
		{
			transform = default;
			if (!TryTip(out _, out double4 placed)) return false;
			transform = (float4)placed;
			return true;
		}
#endif

		private readonly Dictionary<int, Vector3> debugKnots = new();
		private readonly HashSet<(int, int)> debugPairs = new();

		public void AddDebugLines(List<Vector3> walkLines, List<Vector3> matchLines, float axisLength, Vector3 head, float radius)
		{
			const int maxKnots = 64, maxMatches = 256;
			debugKnots.Clear();
			debugPairs.Clear();
			for (int k = knots.Length - 1; k >= 0 && debugKnots.Count < maxKnots; k--)
			{
				if (IsForgotten(KnotKeys.Owner(keys[k]))) continue;
				KeyframeGraphKnot knot = knots[k];
				Pose4 pose = Transform(k, knot.path);
				Vector3 at = pose.Apply(knot.origin);
				if ((at - head).sqrMagnitude > radius * radius) continue;
				debugKnots.Add(k, at);
				Quaternion rotation = pose.Rotation;
				walkLines.Add(at);
				walkLines.Add(at + rotation * Vector3.up * (axisLength * 0.75f));
				walkLines.Add(at);
				walkLines.Add(at + rotation * Vector3.right * (axisLength * 0.5f));
				walkLines.Add(at);
				walkLines.Add(at + rotation * Vector3.forward * axisLength);
				if (knot.previous < 0) continue;
				walkLines.Add(at);
				walkLines.Add(WorldOfKnot(knot.previous));
			}

			if (debugKnots.Count == 0) return;
			for (int e = edges.Length - 1; e >= 0 && debugPairs.Count < maxMatches; e--)
			{
				KeyframeEdge edge = edges[e];
				int a = edge.knotA, b = edge.knotB;
				if (a == b) continue;
				bool nearA = debugKnots.TryGetValue(a, out Vector3 atA);
				bool nearB = debugKnots.TryGetValue(b, out Vector3 atB);
				if (!nearA && !nearB) continue;
				// Multiple view matches between the same knots occupy exactly the same line.
				if (!debugPairs.Add(a < b ? (a, b) : (b, a))) continue;
				matchLines.Add(nearA ? atA : WorldOfKnot(a));
				matchLines.Add(nearB ? atB : WorldOfKnot(b));
			}
		}

		private Vector3 WorldOfKnot(int knot) => Transform(knot, knots[knot].path).Apply(knots[knot].origin);

		/// <summary>Raw tracking to the map at this far along a knot's stretch, between it and the next.</summary>
		public Pose4 Transform(int knot, float path)
		{
			double4 x = state[knot];
			int next = knots[knot].next;
			if (next >= 0)
			{
				float span = knots[next].path - knots[knot].path;
				if (span > 1e-3f)
				{
					double4 toNext = state[next] - x;
					toNext.w = KeyframeGraphSolveJob.WrapAngle(toNext.w);
					x += toNext * math.saturate((path - knots[knot].path) / span);
				}
			}

			return new Pose4((float3)x.xyz, Pose4.WrapAngle((float)x.w));
		}

		/// <summary>Call every frame.</summary>
		public void Update()
		{
			if (!settings.enabled) return;
			// Leave a worker free for frame-critical jobs while the graph catches up.
			if (solving) UpdateSolve();
			else if (pendingPasses.Count > 0) SelectOverlappingViews();
			else if (!edgeInFlight && edgesSinceSolve >= settings.minNewEdges && Time.unscaledTime >= nextSolve && SyncBus.IsAuthority)
				BeginSolve();
			else if (edgeInFlight || passes.Count > 0 || waiting.Count > 0)
				UpdatePairs();
			// once for all the edges a frame brought: an upload can hold hundreds
			if (tipIsStale) PlaceTipLocally();
		}

		// ---- pairs ---------------------------------------------------------------

		private void UpdatePairs()
		{
			using AndroidTrace trace = new("KeyframeGraph.UpdatePairs");
			if (edgeInFlight)
			{
				if (!edgeHandle.IsCompleted) return;
				edgeHandle.Complete();
				edgeInFlight = false;
				pairSeconds += Time.realtimeSinceStartup - pairBegan;
#if UNITY_EDITOR
				PairLog.Add(FormattableString.Invariant($"{pairNote},{edgeResult[0].inliers}"));
#endif
				KeyframeEdge edge = edgeResult[0];
				if (edge.inliers > 0)
				{
					// measured around the prior: back into B's raw frame, as edges are kept
					edge.pointB = priorToOlder.ApplyInverse(edge.pointB);
					edge.yaw = Pose4.WrapAngle(edge.yaw + priorToOlder.yaw);
					keyA = MostMatchedKey(edge.inliers);
					AddEdge(keyA, keyB, edge);
					if (VisualAlignmentDebugView.ShowFeatures && KnotKeys.Owner(keyB) == Owner)
						for (int i = 0; i < edge.inliers; i++)
							LandmarkMatched(landmarkOfRow[inliersOfA[i]]);
					edgeLagSum += Time.unscaledTime - newerAt;
					edgeLagCount++;
				}
				else pairsLost[-edge.inliers]++;
				return;
			}

			if (Time.unscaledTime < nextPair) return;

			if (passes.Count == 0)
			{
				BeginNextKeyframe();
				return;
			}

			OlderPass pass = passes[0];
			passes.RemoveAt(0);
			SchedulePass(pass);
			Recycle(pass);
			if (passes.Count == 0) newerCamera = null;
			nextPair = Time.unscaledTime + 1f / math.max(settings.pairsPerSecond, 0.1f);
		}

		// the knot most of an edge's inliers hang off: the one it ties the new view to
		private ulong MostMatchedKey(int inliers)
		{
			inliersOfKey.Clear();
			ulong best = 0;
			int bestCount = 0;
			for (int i = 0; i < inliers; i++)
			{
				ulong key = keyOfRow[inliersOfA[i]];
				inliersOfKey.TryGetValue(key, out int count);
				inliersOfKey[key] = ++count;
				if (count <= bestCount) continue;
				bestCount = count;
				best = key;
			}

			return best;
		}

		// the newest keyframe's own side, and which older passes it will try
		private void BeginNextKeyframe()
		{
			while (waiting.Count > 0)
			{
				(VisualKeyframe keyframe, float at) = waiting[^1];
				waiting.RemoveAt(waiting.Count - 1);
				if (!LoadNewer(keyframe)) continue;
				newerAt = at;
				SelectOlder(keyframe);
				return;
			}
		}

		// the passes of its place with the views nearest it and most alike in heading, the likeliest first
		private void SelectOlder(VisualKeyframe newer)
		{
			using AndroidTrace trace = new("KeyframeGraph.SelectOlder");
			VisualMap map = localizer.Map;
			float maxCosine = math.cos(math.radians(settings.pairAngle));
			Vector3 at = newer.camera.position, forward = newer.camera.forward;
			bool newerIsOwn = track.IsOwn(newer.node);
			foreach (VisualKeyframe k in map.Keyframes)
			{
				if (k == newer || k.node == 0) continue;
				bool own = track.IsOwn(k.node);
				// another headset's view: no walk or clock in common with this one, and it is
				// matched against only what its owner can't have, what this headset hasn't shared
				if (newerIsOwn ? own && k.timestampNs >= newer.timestampNs : !own || k.shared) continue;
				Vector3 to = k.camera.position - at;
				to.y = 0;
				if (to.sqrMagnitude > settings.pairDistance * settings.pairDistance) continue;
				float cosine = Vector3.Dot(k.camera.forward, forward);
				if (cosine < maxCosine) continue;
				if (newerIsOwn && own && track.Walked(k.node, newer.node) < settings.pairMinWalk) continue;
				candidates.Add((to.magnitude + math.degrees(math.acos(math.saturate(cosine))) / 10f, k));
			}

			candidates.Sort((x, y) => x.likeness.CompareTo(y.likeness));
			long passNs = (long)(math.max(settings.passSeconds, 0.1f) * 1e9);
			foreach ((float _, VisualKeyframe k) in candidates)
			{
				if (!TryKey(k.node, out ulong key) || !knotByKey.TryGetValue(key, out int knot) || IsForgotten(KnotKeys.Owner(key))) continue;
				// one stretch of tracking only: its views' landmarks share a raw frame, and another's don't
				long passKey = ((long)walkOfKnot[knot] << 32) ^ (k.timestampNs / passNs);
				if (!passByKey.TryGetValue(passKey, out OlderPass pass))
				{
					pass = sparePasses.Count > 0 ? sparePasses.Pop() : new OlderPass();
					pass.overlap = 0;
					passByKey[passKey] = pass;
					pendingPasses.Enqueue(pass);
				}

				pass.views.Add(k);
			}

			if (pendingPasses.Count > 0) newerCamera = newer;
			candidates.Clear();
			passByKey.Clear();
		}

		// Finish the current view before yielding. A cold view may need to rebuild all of its ranged features.
		private const double OverlapSecondsPerFrame = 0.00045;

		private void SelectOverlappingViews()
		{
			using AndroidTrace trace = new("KeyframeGraph.FilterViews");
			double deadline = Time.realtimeSinceStartupAsDouble + OverlapSecondsPerFrame;
			while (pendingPasses.Count > 0 && passes.Count < settings.passesPerKeyframe)
			{
				OlderPass pass = pendingPasses.Peek();
				while (nextView < pass.views.Count && selectedViews.Count < settings.viewsPerPass)
				{
					VisualKeyframe view = pass.views[nextView++];
					if (!localizer.Map.Holds(view)) continue;
					int overlapLimit = math.max(settings.minInliers, settings.minOverlap - pass.overlap);
					int overlap = Overlap(newerCamera, view, overlapLimit);
					if (overlap >= settings.minInliers)
					{
						selectedViews.Add(view);
						pass.overlap += overlap;
					}

					if (Time.realtimeSinceStartupAsDouble >= deadline) return;
				}

				pendingPasses.Dequeue();
				if (pass.overlap >= settings.minOverlap && selectedViews.Count > 0)
				{
					pass.views.Clear();
					pass.views.AddRange(selectedViews);
					passes.Add(pass);
				}
				else Recycle(pass);

				selectedViews.Clear();
				nextView = 0;
			}

			while (pendingPasses.TryDequeue(out OlderPass unused)) Recycle(unused);
			if (passes.Count == 0) newerCamera = null;
		}

		// Only the editor pair log needs an exact count beyond the view and pass thresholds.
		private int Overlap(VisualKeyframe newer, VisualKeyframe older, int overlapLimit)
		{
			OlderView view = LoadOlder(older, acceptOldDepths: true);
			int count = CountOverlap(newer, older, view, overlapLimit);
			// Cached points may qualify a pass cheaply. Only current points can rule one out.
			if (count < overlapLimit && view.depthRevision != localizer.Map.DepthRevision)
				return CountOverlap(newer, older, LoadOlder(older), overlapLimit);
			return count;
		}

		private int CountOverlap(VisualKeyframe newer, VisualKeyframe older, OlderView view, int overlapLimit)
		{
			if (view.count < settings.minInliers) return 0;
#if UNITY_EDITOR
			overlapLimit = int.MaxValue;
#endif
			PinholeCamera camera = newer.intrinsics;
			float width = 2 * camera.cx, height = 2 * camera.cy;
			Pose4 toOlder = PriorToOlder(older.node);
			float3 center = toOlder.Apply(centerB);
			quaternion toCamera = math.conjugate(math.mul(toOlder.Rotation, rotationB));
			int count = 0;
			for (int i = 0; i < view.count; i++)
			{
				float3 p = math.mul(toCamera, view.rows[i].point - center);
				if (p.z < 0.1f) continue;
				float x = camera.fx * p.x / p.z + camera.cx, y = camera.fy * p.y / p.z + camera.cy;
				if (x >= 0 && y >= 0 && x < width && y < height)
				{
					count++;
					if (count >= overlapLimit) break;
				}
			}

			return count;
		}

		public bool IsRanged(Landmark l) => l.IsUsable && IsRanged(settings, l.inverseDepth, l.inverseDepthSigma);

		public static bool IsRanged(Settings settings, float inverseDepth, float inverseDepthSigma) =>
			inverseDepth >= settings.minInverseDepth && inverseDepthSigma < settings.maxDepthSigmaShare * inverseDepth;

		// where the graph puts the newer view's raw frame in an older view's: both knots' transforms to
		// the map, as solved so far. Identity until a solve has placed them, which is raw frames agreeing
		private Pose4 PriorToOlder(ulong olderNode)
		{
			if (!TryKey(olderNode, out ulong keyA) || !knotByKey.TryGetValue(keyA, out int knotA) || !knotByKey.TryGetValue(keyB, out int knotB)) return Pose4.Identity;
			return Pose4.Between(Pose4.FromPacked((float4)state[knotA]), Pose4.FromPacked((float4)state[knotB]));
		}

		/// <summary>How far a landmark may really lie along the ray that ranged it, metres: its fit's sigma, at most its depth.</summary>
		public static float DepthDoubt(float inverseDepth, float inverseDepthSigma)
		{
			float depth = 1 / inverseDepth;
			return float.IsFinite(inverseDepthSigma) ? math.min(inverseDepthSigma * depth * depth, depth) : depth;
		}

		// a landmark where the tracking that made it placed it: no graph in it
		public float3 RawPoint(Landmark l)
		{
			float3 inNode = (float3)l.reference.position + math.mul(l.reference.rotation, l.bearing) / l.inverseDepth;
			return track.CorrectionOf(l.node).ApplyInverse(inNode);
		}

		// its strongest features: only their rays and descriptors, which it has from the start
		private bool LoadNewer(VisualKeyframe keyframe)
		{
			if (!TryKey(keyframe.node, out keyB) || IsForgotten(KnotKeys.Owner(keyB))) return false;
			FeatureSet features = keyframe.features;
			int rows = math.min(features.Count, NewerFeatures);
			NativeArray<half>.Copy(features.descriptors, 0, descriptorsB, 0, rows * FeatureSet.DescriptorSize);
			for (int j = 0; j < rows; j++) raysB[j] = keyframe.intrinsics.Ray(features.keypoints[j]);
			countB = rows;
			angularSigma = settings.pixelSigma / keyframe.intrinsics.fx;

			Pose raw = track.CorrectionOf(keyframe.node).Inverse.Apply(keyframe.cameraInNode);
			centerB = raw.position;
			rotationB = raw.rotation;
			for (int i = 0; i < rows; i++) raysB[i] = math.mul(rotationB, raysB[i]);
			return true;
		}

		private OlderView LoadOlder(VisualKeyframe keyframe, bool acceptOldDepths = false)
		{
			VisualMap map = localizer.Map;
			if (olderViews.TryGetValue(keyframe, out OlderView view) &&
			    (view.depthRevision == map.DepthRevision || acceptOldDepths && !view.refreshBeforeOverlap)) return view;

			int count = 0;
			for (int j = 0; j < keyframe.features.Count && count < gatheredRows.Length; j++)
			{
				int id = keyframe.landmarks[j];
				if (id < 0 || !map.TryGetLandmark(id, out Landmark l) || !IsRanged(l)) continue;
				Pose4 correction = track.CorrectionOf(l.node);
				float3 direction = math.mul(l.reference.rotation, l.bearing);
				gatheredRows[count++] = new RangedFeature
				{
					feature = j, landmark = id,
					point = correction.ApplyInverse((float3)l.reference.position + direction / l.inverseDepth),
					doubt = Pose4.RotateY(direction, -correction.yaw) * DepthDoubt(l.inverseDepth, l.inverseDepthSigma)
				};
			}

			view.rows ??= Array.Empty<RangedFeature>();
			if (count > view.rows.Length)
				view.rows = new RangedFeature[math.min(gatheredRows.Length, math.max(count, view.rows.Length * 5 / 4))];
			Array.Copy(gatheredRows, view.rows, count);
			view.count = count;
			view.depthRevision = map.DepthRevision;
			view.refreshBeforeOverlap = false;
			olderViews[keyframe] = view;
			return view;
		}

		private void SchedulePass(OlderPass pass)
		{
			using AndroidTrace trace = new("KeyframeGraph.SchedulePass");
			if (pass.views.Count == 0) return;
			const int d = FeatureSet.DescriptorSize;
			Span<half> descriptors = descriptorsA.AsSpan();
			pooledLandmarks.Clear();
			int rows = 0;
			foreach (VisualKeyframe keyframe in pass.views)
			{
				if (!TryKey(keyframe.node, out ulong key) || key == keyB || IsForgotten(KnotKeys.Owner(key))) continue;
				if (rows == pointsA.Length)
				{
					// A skipped view must see pending depth refits before its next overlap test.
					if (olderViews.TryGetValue(keyframe, out OlderView skipped) && skipped.depthRevision != localizer.Map.DepthRevision)
					{
						skipped.refreshBeforeOverlap = true;
						olderViews[keyframe] = skipped;
					}
					continue;
				}

				OlderView view = LoadOlder(keyframe);
				for (int i = 0; i < view.count && rows < pointsA.Length; i++)
				{
					ref readonly RangedFeature row = ref view.rows[i];
					if (!pooledLandmarks.Add(row.landmark)) continue;
					keyframe.features.descriptors.AsSpan(row.feature * d, d).CopyTo(descriptors.Slice(rows * d, d));
					pointsA[rows] = row.point;
					depthAxisA[rows] = row.doubt;
					landmarkOfRow[rows] = row.landmark;
					keyOfRow[rows] = key;
					rows++;
				}
			}

			if (rows < settings.minInliers) return;
			priorToOlder = PriorToOlder(pass.views[0].node);
			math.sincos(priorToOlder.yaw, out float sine, out float cosine);
			for (int j = 0; j < countB; j++)
			{
				float3 ray = raysB[j];
				raysBToOlder[j] = new float3(cosine * ray.x + sine * ray.z, ray.y, -sine * ray.x + cosine * ray.z);
			}
			PairsTried++;
			pairBegan = Time.realtimeSinceStartup;
#if UNITY_EDITOR
			VisualKeyframe nearest = pass.views[0];
			Vector3 toOlder = nearest.camera.position - newerCamera.camera.position;
			toOlder.y = 0;
			pairNote = FormattableString.Invariant($"{(track.IsOwn(nearest.node) ? 1 : 0)},{toOlder.magnitude:F2},{Vector3.Angle(nearest.camera.forward, newerCamera.camera.forward):F1},{pass.overlap},{rows},{countB}");
#endif
			edgeHandle = new KeyframeEdgeJob
			{
				descriptorsA = descriptorsA, descriptorsB = descriptorsB,
				pointsA = pointsA, raysB = raysBToOlder, depthAxisA = depthAxisA,
				countA = rows, countB = countB,
				centerB = priorToOlder.Apply(centerB), angularSigma = angularSigma,
				minInliers = settings.minInliers, maxYawSigma = math.radians(settings.maxYawSigmaDegrees), robustSigmas = settings.edgeRobustSigmas, gncSigmas = settings.edgeGncSigmas,
				seed = seed++, result = edgeResult, inliersOfA = inliersOfA,
			}.Schedule();
			JobHandle.ScheduleBatchedJobs();
			edgeInFlight = true;
		}

		// ---- solving -------------------------------------------------------------

		private void UpdateSolve()
		{
			if (!solveHandle.IsCompleted) return;
			solveHandle.Complete();
			if (discardSolve)
			{
				EndSolve();
				return;
			}

			solveIteration++;
			if (solveIteration < settings.iterations && largestStep[0] > SettledStep) ScheduleStep();
			else FinishSolve();
		}

		// a step under this, meters or radians, ends a solve: the next solve starts from where this one stopped
		private const double SettledStep = 5e-4;

		// how far a knot moves before anyone else hears of it, meters and radians
		private const float MinTold = 0.003f, MinToldYaw = 0.0002f;

		// The system's cost grows with the cube of its knots, and a long game's would stall a
		// headset's worker for seconds. Past the limit the older half is solved in groups along each
		// walk, each as one rigid piece. Every knot keeps its own place and its name on other
		// headsets, and moves with its group
		private void GroupKnots()
		{
			groupOf.ResizeUninitialized(solveKnotCount);
			groupFirst.ResizeUninitialized(solveKnotCount);
			if (groupSize.Length < solveKnotCount)
			{
				groupSize = new int[solveKnotCount * 2];
				groupWas = new double4[solveKnotCount * 2];
			}

			int limit = math.max(settings.maxSolveKnots, 32), older = solveKnotCount - limit / 2;
			int perGroup = older > 0 ? (older + limit / 2 - 1) / (limit / 2) : 1;
			if (solveKnotCount <= limit) perGroup = 1;
			solveGroupCount = 0;
			for (int k = 0; k < solveKnotCount; k++)
			{
				int previous = knots[k].previous;
				if (perGroup > 1 && k < older && previous >= 0 && groupSize[groupOf[previous]] < perGroup)
				{
					groupOf[k] = groupOf[previous];
					groupSize[groupOf[k]]++;
					continue;
				}

				groupOf[k] = solveGroupCount;
				groupFirst[solveGroupCount] = k;
				groupSize[solveGroupCount++] = 1;
			}
		}

		/// <summary>What a pair of views' edge is worth, from its inliers and the way its point lies from the camera, in the map.</summary>
		public static KeyframeEdgeWeight WeightOfPair(Settings settings, float inliers, float3 toPoint) =>
			new EdgeWeighting(settings).WeightOfPair(inliers, toPoint);

		private readonly struct EdgeWeighting
		{
			private readonly float alongSpread, acrossSpread, heightSpread, sigmaFloor, yawSpread, yawFloorDegrees;

			public EdgeWeighting(Settings settings)
			{
				alongSpread = settings.edgeAlongSpread;
				acrossSpread = settings.edgeAcrossSpread;
				heightSpread = settings.edgeHeightSpread;
				sigmaFloor = settings.edgeSigmaFloor;
				yawSpread = settings.edgeYawSpread;
				yawFloorDegrees = settings.edgeYawFloorDegrees;
			}

			public KeyframeEdgeWeight WeightOf(in KeyframeEdge edge, float3 origin, float yaw)
			{
				if (edge.inliers <= MeasuredTie)
					return new KeyframeEdgeWeight
					{
						sight = new float3(1, 0, 0),
						along = edge.positionInformation, across = edge.positionInformation, height = edge.positionInformation,
						yaw = edge.yawInformation,
					};

				return WeightOfPair(edge.inliers, Pose4.RotateY(edge.pointB - origin, yaw));
			}

			private float Information(float sigma) => 1f / math.square(math.max(sigma, sigmaFloor));

			public KeyframeEdgeWeight WeightOfPair(float inliers, float3 toPoint)
			{
				float reach = math.length(toPoint);
				float rootInliers = math.sqrt(inliers);
				toPoint.y = 0;
				return new KeyframeEdgeWeight
				{
					sight = math.normalizesafe(toPoint, new float3(1, 0, 0)),
					along = Information(alongSpread * reach / inliers),
					across = Information(acrossSpread * reach / rootInliers),
					height = Information(heightSpread * reach / rootInliers),
					yaw = 1f / math.square(math.radians(math.max(yawSpread / rootInliers, yawFloorDegrees))),
				};
			}
		}

		[BurstCompile]
		private struct PrepareSolveJob : IJob
		{
			public NativeArray<KeyframeGraphKnot> knots;
			public NativeArray<double4> state;
			public NativeArray<KeyframeEdge> edges;
			[WriteOnly] public NativeArray<KeyframeEdgeWeight> weights;
			[ReadOnly] public NativeArray<int> groupOf, groupFirst;
			public EdgeWeighting weighting;

			public void Execute()
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				FixedString64Bytes traceName = "KeyframeGraph.PrepareSolve";
				using AndroidTrace trace = new(ref traceName.ElementAt(0));
#endif
				bool grouped = groupFirst.Length < knots.Length;
				for (int e = 0; e < edges.Length; e++)
				{
					KeyframeEdge edge = edges[e];
					weights[e] = weighting.WeightOf(edge, knots[edge.knotB].origin, (float)state[edge.knotB].w);
					if (!grouped) continue;
					edge.yaw -= MoveToGroup(ref edge.knotB, ref edge.pointB);
					edge.yaw += MoveToGroup(ref edge.knotA, ref edge.pointA);
					edges[e] = edge;
				}

				if (!grouped) return;

				// Groups are numbered by first occurrence, so compacting in order never overwrites a later knot.
				for (int k = 0; k < knots.Length; k++)
				{
					int g = groupOf[k];
					KeyframeGraphKnot knot = knots[k];
					if (k == groupFirst[g])
					{
						if (knot.previous >= 0) knot.previous = groupOf[knot.previous];
						knot.next = -1;
						knots[g] = knot;
						state[g] = state[k];
					}
					else if (knot.isFixed)
					{
						KeyframeGraphKnot group = knots[g];
						group.isFixed = true;
						knots[g] = group;
					}
				}
			}

			private float MoveToGroup(ref int index, ref float3 point)
			{
				int knot = index;
				index = groupOf[knot];
				int first = groupFirst[index];
				if (first == knot) return 0;
				float4 from = (float4)state[knot], to = (float4)state[first];
				point = Pose4.RotateY(Pose4.RotateY(point, from.w) + from.xyz - to.xyz, -to.w);
				return from.w - to.w;
			}
		}

		private void BeginSolve()
		{
			using AndroidTrace trace = new("KeyframeGraph.BeginSolve");
			edgesSinceSolve = 0;
			solveKnotCount = knots.Length;
			GroupKnots();

			// Matching and network updates can keep changing the live graph during the solve.
			solveKnots.CopyFrom(knots.AsArray().AsReadOnlySpan());
			solveState.CopyFrom(state.AsArray().AsReadOnlySpan());
			solveEdges.CopyFrom(edges.AsArray().AsReadOnlySpan());
			solveWeights.ResizeUninitialized(edges.Length);
			for (int e = 0; !ownEdgesSolved && e < edges.Length; e++)
			{
				KeyframeEdge edge = edges[e];
				ownEdgesSolved = KnotKeys.Owner(keys[edge.knotB]) == Owner || KnotKeys.Owner(keys[edge.knotA]) == Owner;
			}

			solving = true;
			discardSolve = false;
			solveIteration = 0;
			solveBegan = Time.realtimeSinceStartup;
			ScheduleStep();
		}

		private void ScheduleStep()
		{
			KeyframeGraphSolveJob step = SolveStep(solveKnots.AsArray().GetSubArray(0, solveGroupCount), solveEdges.AsArray(),
				solveWeights.AsArray(), solveState.AsArray().GetSubArray(0, solveGroupCount), largestStep);
			JobHandle dependency = default;
			if (solveIteration == 0)
			{
				dependency = new PrepareSolveJob
				{
					knots = solveKnots.AsArray(),
					state = solveState.AsArray(),
					edges = solveEdges.AsArray(),
					weights = solveWeights.AsArray(),
					groupOf = groupOf.AsArray(),
					groupFirst = groupFirst.AsArray().GetSubArray(0, solveGroupCount),
					weighting = new EdgeWeighting(settings)
				}.Schedule();
			}
			solveHandle = step.Schedule(dependency);
			JobHandle.ScheduleBatchedJobs();
		}

		private KeyframeGraphSolveJob SolveStep(NativeArray<KeyframeGraphKnot> stepKnots, NativeArray<KeyframeEdge> stepEdges, NativeArray<KeyframeEdgeWeight> stepWeights, NativeArray<double4> stepState, NativeArray<double> stepTaken) => new()
		{
			knots = stepKnots,
			edges = stepEdges,
			weights = stepWeights,
			state = stepState,
			largestStep = stepTaken,
			positionRateSquared = (double)settings.driftRate * settings.driftRate,
			yawRateSquared = math.square((double)math.radians(settings.driftYawRateDegrees)),
			positionFloorSquared = 0.005 * 0.005,
			yawFloorSquared = math.square(math.radians(0.02)),
			huber = settings.huber,
		};

		private void FinishSolve()
		{
			using AndroidTrace trace = new("KeyframeGraph.FinishSolve");
			float moved = 0;
			bool telling = SyncBus.Active;
			for (int g = 0; g < solveGroupCount; g++) groupWas[g] = state[groupFirst[g]];
			for (int k = 0; k < solveKnotCount; k++)
			{
				float3 origin = knots[k].origin;
				int group = groupOf[k];
				double4 before = state[k], after = solveState[group];
				if (k != groupFirst[group])
				{
					double4 was = groupWas[group];
					double turned = after.w - was.w;
					math.sincos(turned, out double sine, out double cosine);
					double3 offset = before.xyz - was.xyz;
					after = new double4(cosine * offset.x + sine * offset.z + after.x, offset.y + after.y, -sine * offset.x + cosine * offset.z + after.z, before.w + turned);
				}
				float4 now = (float4)after;
				if (math.any((float4)before != now)) Revision++;
				float3 placedNow = Pose4.RotateY(origin, now.w) + now.xyz;
				moved = math.max(moved, math.distance(Pose4.RotateY(origin, (float)before.w) + (float3)before.xyz, placedNow));
				state[k] = after;
				ulong key = keys[k];
				if (KnotKeys.Owner(key) != Owner) track.SetOtherWorld(KnotKeys.Node(key), new Pose4(now.xyz, now.w));

				// everyone hears of what moved enough to matter
				float4 sent = sentPoses[k];
				if (telling && (math.distancesq(Pose4.RotateY(origin, sent.w) + sent.xyz, placedNow) > MinTold * MinTold || math.abs(sent.w - now.w) > MinToldYaw))
				{
					solvedPoses.Add(new PoseMessage { key = key, transform = now });
					sentPoses[k] = now;
				}
			}

			if (ownEdgesSolved && lastOwnKnot >= 0 && lastOwnKnot < solveKnotCount)
			{
				tipKnot = lastOwnKnot;
				tipGeneration = lastKnotGeneration;
			}

			LastSolveMoved = moved;
			LastSolveSeconds = Time.realtimeSinceStartup - solveBegan;
			Solves++;
			track.ApplyGraph(this);
			localizer.Map.RefreshPlacement();
			EndSolve();
			PlaceTipLocally();
			nextSolve = Time.unscaledTime + math.max(settings.solveInterval, settings.solveCostMultiple * LastSolveSeconds);
		}

		private void EndSolve()
		{
			solving = false;
			discardSolve = false;
		}
	}
}
