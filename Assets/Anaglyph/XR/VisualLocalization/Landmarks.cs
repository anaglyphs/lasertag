using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>
	/// Where keyframes are anchored: nodes along the headset's track. Keyframes and
	/// landmarks are stored relative to a node, and how far apart two nodes are in expected
	/// drift decides whether their keyframes may be triangulated together (consecutive
	/// views: yes; the same place after a long walk: no, that is a revisit the graph ties on).
	/// </summary>
	public interface IKeyframeAnchoring
	{
		/// <summary>
		/// The node a camera at this tracking-space pose belongs to now, and the camera
		/// relative to that node. False when no node is being tracked.
		/// </summary>
		bool TryAnchor(Pose cameraInTrackingSpace, out ulong node, out Pose cameraInNode);

		/// <summary>The node's pose in the shared world, as the graph has it now.</summary>
		bool TryGetNodeWorld(ulong node, out Pose world);

		/// <summary>The node's pose as tracking alone has it: what a landmark's depth is fitted through, so no solve feeds back into it.</summary>
		bool TryGetNodeRaw(ulong node, out Pose raw) => TryGetNodeWorld(node, out raw);

		/// <summary>Expected tracking drift between two nodes, meters; +∞ when unconnected.</summary>
		float Drift(ulong a, ulong b);

		/// <summary>
		/// The part of <see cref="Drift"/> the walk between two nodes accounts for, meters: an
		/// anchoring that also counts correction steps as drift leaves them out here.
		/// </summary>
		float WalkDrift(ulong a, ulong b) => Drift(a, b);
	}

	/// <summary>
	/// The node poses a set of landmarks needs in raw tracking, copied on the main thread, so
	/// their fits can run on a worker.
	/// </summary>
	public sealed class NodePoseSnapshot : IKeyframeAnchoring
	{
		private readonly Dictionary<ulong, Pose> worlds = new();

		public NodePoseSnapshot(IKeyframeAnchoring source, IEnumerable<Landmark> landmarks)
		{
			foreach (Landmark l in landmarks)
			{
				Add(source, l.node);
				foreach (Observation o in l.observations) Add(source, o.node);
			}
		}

		private void Add(IKeyframeAnchoring source, ulong node)
		{
			if (!worlds.ContainsKey(node) && source.TryGetNodeRaw(node, out Pose raw)) worlds[node] = raw;
		}

		public bool TryAnchor(Pose cameraInTrackingSpace, out ulong node, out Pose cameraInNode)
		{
			node = 0;
			cameraInNode = default;
			return false;
		}

		public bool TryGetNodeWorld(ulong node, out Pose world) => worlds.TryGetValue(node, out world);
		public float Drift(ulong a, ulong b) => a == b ? 0 : float.PositiveInfinity;
	}

	/// <summary>One sighting of a landmark: the camera, relative to its node, and the ray it saw it along.</summary>
	public struct Observation
	{
		/// <summary>Null once the keyframe has been evicted; the sighting itself stays valid.</summary>
		public VisualKeyframe keyframe;
		public int feature;
		public ulong node;
		public Pose cameraInNode;
		/// <summary>Unit ray in the camera's Unity axes.</summary>
		public float3 ray;
		/// <summary>The feature's localization noise as an angle, radians.</summary>
		public float angularSigma;
	}

	/// <summary>
	/// A feature tracked across keyframes, parameterized by inverse depth along the ray of
	/// the camera that first saw it: ρ = 0 is a point at infinity, a direction alone, and
	/// σρ says how well triangulation (or a depth sensor) has ranged it. A building a
	/// block away ends up with ρ ≈ 0 and a σρ that keeps it out of translation while it
	/// still pins yaw; a corner of the room ends up with a tight ρ.
	/// </summary>
	public sealed class Landmark
	{
		public int id;
		/// <summary>The headset that made it, and its id for it there: the same on every headset.</summary>
		public uint owner;
		public int ownerId;
		public ulong node;
		/// <summary>The reference camera relative to <see cref="node"/>; while it is being fitted, observations[0] is its sighting.</summary>
		public Pose reference;
		/// <summary>Unit ray from the reference camera, its Unity axes.</summary>
		public float3 bearing;
		public float inverseDepth;
		public float inverseDepthSigma = float.PositiveInfinity;
		/// <summary>What a depth sensor read along the reference ray, and its sigma; a zero sigma for no reading, or one the sightings contradicted.</summary>
		public float sensedInverseDepth, sensedInverseDepthSigma;
		public readonly List<Observation> observations = new();
		/// <summary>Keyframe features pointing at this landmark; it is dropped at zero.</summary>
		public int references;
		/// <summary>
		/// Triangulated well enough to use and share. Later keyframes may sight it, and only
		/// those farther along the same walk join its fit (<see cref="VisualMapper.Settings.refineEstablishedLandmarks"/>).
		/// </summary>
		public bool established;
		/// <summary>The depth other headsets last got for it; 0 until it has been sent.</summary>
		public float sentInverseDepth, sentInverseDepthSigma;
		/// <summary>Other headsets last got it before it was established: as a direction.</summary>
		public bool sentUnestablished;
		/// <summary>
		/// The depth sigma another headset or a file may rely on. Until it is established a landmark is a
		/// direction to them: two sightings agree along their epipolar line whether or not they are one point.
		/// </summary>
		public float SharedInverseDepthSigma => inverseDepthSigma;
		/// <summary>This landmark as it goes to a file or another headset, once it no longer changes.</summary>
		internal VisualMapData.Landmark wire;
		internal bool hasWire;

		/// <summary>Takes a depth sensor's reading along the reference ray: the fit weighs it with the sightings.</summary>
		public void SetSensedRange(SensedRange range)
		{
			if (!range.IsKnown) return;
			sensedInverseDepth = 1f / range.meters;
			sensedInverseDepthSigma = range.sigma / (range.meters * range.meters);
		}

		/// <summary>Seen from at least two keyframes, or received fixed with only some of the views that founded it.</summary>
		public bool IsUsable => observations.Count >= 2 || established;

		/// <summary>The reference ray in the world, through the anchoring's current node poses.</summary>
		public bool TryPlace(IKeyframeAnchoring anchoring, out float3 origin, out float3 direction)
		{
			origin = direction = default;
			if (anchoring == null || !anchoring.TryGetNodeWorld(node, out Pose nodeWorld)) return false;
			PlaceThrough(nodeWorld, out origin, out direction);
			return true;
		}

		/// <summary>The reference ray in the world, through this pose of its node.</summary>
		public void PlaceThrough(Pose nodeWorld, out float3 origin, out float3 direction)
		{
			Pose camera = reference.GetTransformedBy(nodeWorld);
			origin = camera.position;
			direction = math.mul(camera.rotation, bearing);
		}

		public static bool TryCamera(IKeyframeAnchoring anchoring, ulong node, Pose cameraInNode, out Pose camera)
		{
			camera = default;
			if (anchoring == null || !anchoring.TryGetNodeWorld(node, out Pose world)) return false;
			camera = cameraInNode.GetTransformedBy(world);
			return true;
		}

		/// <summary>
		/// Fits ρ to every sighting (Gauss-Newton on the angular residuals, with the depth
		/// sensor's reading as one more measurement when there is one) and drops sightings
		/// that disagree, or the reading when it is the one that does. Returns the dropped
		/// sightings so their keyframes can be unlinked.
		/// </summary>
		public List<Observation> Estimate(IKeyframeAnchoring anchoring, float outlierSigmas = 3f) =>
			Apply(Fit(observations.ToArray(), anchoring, outlierSigmas));

		/// <summary>A fit of a landmark to a copy of its sightings: made on a worker, applied back on the main thread.</summary>
		public readonly struct Fitted
		{
			public readonly bool placed;
			public readonly float inverseDepth, inverseDepthSigma;
			public readonly List<Observation> dropped;
			/// <summary>The sightings put the landmark somewhere the depth sensor's reading can't be.</summary>
			public readonly bool sensedRangeDropped;

			public Fitted(float inverseDepth, float inverseDepthSigma, List<Observation> dropped, bool sensedRangeDropped)
			{
				placed = true;
				this.inverseDepth = inverseDepth;
				this.inverseDepthSigma = inverseDepthSigma;
				this.dropped = dropped;
				this.sensedRangeDropped = sensedRangeDropped;
			}
		}

		/// <summary>The fit of these sightings. Reads nothing else of the landmark that changes: safe on a worker.</summary>
		public Fitted Fit(ReadOnlySpan<Observation> sightings, IKeyframeAnchoring anchoring, float outlierSigmas = 3f)
		{
			List<Observation> dropped = null;
			if (!TryPlace(anchoring, out float3 origin, out float3 direction)) return default;

			// Sighting zero is the reference camera. Only the other sightings constrain depth.
			int count = math.max(0, sightings.Length - 1);
			Span<FitView> views = count <= 16 ? stackalloc FitView[count] : new FitView[count];
			for (int k = 0; k < count; k++)
				views[k] = new FitView(k + 1, sightings[k + 1], anchoring, origin);

			float fitted = inverseDepth, fittedSigma = inverseDepthSigma;
			float sensed = sensedInverseDepth, sensedSigma = sensedInverseDepthSigma;
			bool sensedRangeDropped = false;
			for (int round = 0, rounds = sensedSigma > 0 ? 4 : 3; round < rounds; round++)
			{
				// a coarse sweep picks the basin: the sensor's reading is one of the places to start
				float rho = 0;
				float best = Cost(views, rho, direction) + SensedCost(rho, sensed, sensedSigma);
				for (int s = sensedSigma > 0 ? -1 : 0; s < Seeds.Length; s++)
				{
					float seed = s < 0 ? sensed : Seeds[s];
					float cost = Cost(views, seed, direction) + SensedCost(seed, sensed, sensedSigma);
					if (cost >= best) continue;
					best = cost;
					rho = seed;
				}

				double hessian = 0;
				for (int iteration = 0; iteration < 10; iteration++)
				{
					double g = 0;
					hessian = Prior(rho, ref g);
					if (sensedSigma > 0)
					{
						double h = 1.0 / ((double)sensedSigma * sensedSigma);
						g += (rho - sensed) * h;
						hessian += h;
					}
					float step = 1e-4f + 1e-3f * rho;
					for (int k = 0; k < views.Length; k++)
					{
						if (!views[k].Residual(rho, direction, out float2 r)) continue;
						if (!views[k].Residual(rho + step, direction, out float2 r1)) continue;
						float2 j = (r1 - r) / step;
						hessian += math.dot(j, j);
						g += math.dot(j, r);
					}

					if (hessian <= 0) break;
					float delta = (float)(-g / hessian);
					rho = math.clamp(rho + delta, 0, MaxInverseDepth);
					if (math.abs(delta) < 1e-6f) break;
				}

				fitted = rho;
				fittedSigma = hessian > 0 ? (float)(1 / math.sqrt(hessian)) : float.PositiveInfinity;

				// the worst sighting past the gate goes, and the fit is redone without it
				int worst = -1;
				float worstError = outlierSigmas * outlierSigmas * 2;
				for (int k = 0; k < views.Length; k++)
				{
					float e = views[k].Residual(rho, direction, out float2 r) ? math.lengthsq(r) : float.MaxValue;
					if (e <= worstError) continue;
					worstError = e;
					worst = k;
				}

				// the reading goes instead when it is further past its own gate than any sighting is past theirs:
				// a ray that grazed an edge reads the wall behind
				float sensedError = SensedCost(rho, sensed, sensedSigma);
				if (sensedError > outlierSigmas * outlierSigmas && sensedError * 2 >= worstError)
				{
					sensedSigma = 0;
					sensedRangeDropped = true;
					continue;
				}

				if (worst < 0) break;
				(dropped ??= new()).Add(sightings[views[worst].index]);
				views.Slice(worst + 1).CopyTo(views.Slice(worst));
				views = views.Slice(0, views.Length - 1);
			}

			return new Fitted(fitted, fittedSigma, dropped, sensedRangeDropped);
		}

		// the sensor's reading against a depth, in its sigmas squared; nothing without a reading
		private static float SensedCost(float rho, float sensed, float sensedSigma)
		{
			if (!(sensedSigma > 0)) return 0;
			float off = (rho - sensed) / sensedSigma;
			return off * off;
		}

		/// <summary>Takes a fit: the depth, and the sightings it dropped out of this landmark. Returns those, as they are now.</summary>
		public List<Observation> Apply(in Fitted fit)
		{
			if (!fit.placed) return null;
			inverseDepth = fit.inverseDepth;
			inverseDepthSigma = fit.inverseDepthSigma;
			if (fit.sensedRangeDropped) sensedInverseDepthSigma = 0;
			if (fit.dropped == null) return null;

			List<Observation> removed = new(fit.dropped.Count);
			foreach (Observation o in fit.dropped)
			{
				for (int at = 0; at < observations.Count; at++)
				{
					Observation held = observations[at];
					if (held.node != o.node || held.feature != o.feature || !math.all(held.ray == o.ray)) continue;
					removed.Add(held);
					observations.RemoveAt(at);
					break;
				}
			}

			return removed;
		}

		// 1/0.2 m: nearer than the headset can focus a feature from is a bad fit
		private const float MaxInverseDepth = 5f;
		private static readonly float[] Seeds = { 0.03f, 0.1f, 0.2f, 0.33f, 0.5f, 1f, 2f };
		// weak pull toward 5 m keeps ρ defined from a single sighting; far weaker than any real one
		private const float WeakPrior = 0.2f, WeakPriorSigma = 5f;

		private static double Prior(float rho, ref double gradient)
		{
			double h = 1.0 / (WeakPriorSigma * WeakPriorSigma);
			gradient += (rho - WeakPrior) * h;
			return h;
		}

		private static float Cost(ReadOnlySpan<FitView> views, float rho, float3 direction)
		{
			float cost = 0;
			for (int k = 0; k < views.Length; k++)
				cost += views[k].Residual(rho, direction, out float2 r) ? math.min(math.lengthsq(r), 100) : 100;
			return cost;
		}

		// The pose and the axes across a sighting are constant through the seed sweep and all fit iterations.
		private readonly struct FitView
		{
			public readonly int index;
			private readonly bool placed;
			private readonly quaternion rotation;
			private readonly float3 offset, ray, u, v;
			private readonly float angularSigma;

			public FitView(int index, in Observation observation, IKeyframeAnchoring anchoring, float3 origin)
			{
				this.index = index;
				placed = TryCamera(anchoring, observation.node, observation.cameraInNode, out Pose camera);
				rotation = math.conjugate(camera.rotation);
				offset = origin - (float3)camera.position;
				ray = observation.ray;
				u = math.normalize(math.cross(ray, math.abs(ray.y) < 0.9f ? new float3(0, 1, 0) : new float3(1, 0, 0)));
				v = math.cross(ray, u);
				angularSigma = observation.angularSigma;
			}

			public bool Residual(float rho, float3 direction, out float2 residual)
			{
				residual = 0;
				if (!placed) return false;
				float3 h = math.mul(rotation, rho * offset + direction);
				float length = math.length(h);
				if (length < 1e-6f) return false;
				float3 predicted = h / length;
				if (math.dot(predicted, ray) <= 0) return false;
				residual = new float2(math.dot(predicted, u), math.dot(predicted, v)) / angularSigma;
				return true;
			}
		}
	}
}
