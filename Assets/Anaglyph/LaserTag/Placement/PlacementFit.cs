using System;
using UnityEngine;

namespace Anaglyph.LaserTag.Placement
{
	[Flags]
	public enum PlacementSurface
	{
		Floor = 1,
		Wall = 2
	}

	/// <summary>
	/// What an object needs from the spot it is placed on. The object's pivot is the center of the
	/// face resting on the surface: its bottom on a floor, its back on a wall.
	/// </summary>
	[Serializable]
	public struct PlacementRules
	{
		public PlacementSurface surfaces;

		[Tooltip("The object's local box: x across, y up, z front to back.")]
		public Vector3 size;

		[Tooltip("Empty space required around the box, on every side but the one against the surface.")]
		[Min(0)] public float clearance;

		[Tooltip("Share of the footprint that must rest on the surface. Below 1 tolerates holes in the scan.")]
		[Range(0, 1)] public float requiredSupport;

		[Tooltip("Height difference across the footprint still counted as one flat surface.")]
		[Min(0.001f)] public float flatnessTolerance;

		[Tooltip("How far a floor may tilt, or a wall lean, and still count as one.")]
		[Range(0, 45)] public float maxTiltDegrees;

		[Tooltip("What the object can rest on, usually the scanned environment.")]
		public LayerMask supportLayers;

		[Tooltip("What may not be inside the object's box or clearance.")]
		public LayerMask blockingLayers;

		public static PlacementRules Default => new()
		{
			surfaces = PlacementSurface.Floor,
			size = new Vector3(0.5f, 0.5f, 0.5f),
			clearance = 0.1f,
			requiredSupport = 0.85f,
			flatnessTolerance = 0.05f,
			maxTiltDegrees = 15,
			supportLayers = Physics.DefaultRaycastLayers,
			blockingLayers = Physics.DefaultRaycastLayers
		};
	}

	public enum PlacementVerdict
	{
		Fits,
		WrongSurface,
		Unsupported,
		Obstructed
	}

	/// <summary>
	/// Decides whether an object fits where a ray hit. A floor must hold the whole footprint, not just
	/// the aimed point, so a pole or a ledge is refused; the object's box plus clearance must be empty.
	/// Space the scan hasn't reached yet reads as empty.
	/// </summary>
	public static class PlacementFit
	{
		private const int SamplesPerSide = 5;

		/// <param name="floorYawDegrees">World yaw on a floor. A wall decides the object's facing itself.</param>
		/// <param name="pose">Where the object would go, even when it doesn't fit, for showing why.</param>
		public static PlacementVerdict Evaluate(in RaycastHit aim, float floorYawDegrees, in PlacementRules rules,
			out Pose pose)
		{
			pose = new Pose(aim.point, Quaternion.Euler(0, floorYawDegrees, 0));

			if (aim.collider == null || !IsInMask(aim.collider.gameObject.layer, rules.supportLayers))
				return PlacementVerdict.WrongSurface;

			float minAlignment = Mathf.Cos(rules.maxTiltDegrees * Mathf.Deg2Rad);
			float upness = Vector3.Dot(aim.normal, Vector3.up);

			PlacementSurface surface;
			if (upness >= minAlignment)
				surface = PlacementSurface.Floor;
			else if (Mathf.Abs(upness) <= Mathf.Sin(rules.maxTiltDegrees * Mathf.Deg2Rad))
				surface = PlacementSurface.Wall;
			else
				return PlacementVerdict.WrongSurface;

			if (surface == PlacementSurface.Wall)
				pose.rotation = Quaternion.LookRotation(Vector3.ProjectOnPlane(aim.normal, Vector3.up), Vector3.up);

			if ((rules.surfaces & surface) == 0)
				return PlacementVerdict.WrongSurface;

			bool onFloor = surface == PlacementSurface.Floor;
			Vector3 outLocal = onFloor ? Vector3.up : Vector3.forward;
			Vector3 alongLocal = onFloor ? Vector3.forward : Vector3.up;
			float acrossSize = rules.size.x;
			float alongSize = onFloor ? rules.size.z : rules.size.y;
			float outSize = onFloor ? rules.size.y : rules.size.z;

			Vector3 outward = pose.rotation * outLocal;
			Vector3 across = pose.rotation * Vector3.right;
			Vector3 along = pose.rotation * alongLocal;

			if (!TryFindSupport(aim.point, across * acrossSize, along * alongSize, outward, rules, minAlignment,
					out float restingOffset))
				return PlacementVerdict.Unsupported;

			pose.position = aim.point + outward * restingOffset;

			// starts above the surface's own bumps, so the surface never blocks itself
			float lift = rules.flatnessTolerance;
			float boxDepth = Mathf.Max(outSize + rules.clearance - lift, 0.01f);
			Vector3 center = pose.position + outward * (lift + boxDepth / 2);
			Vector3 halfExtents = Abs(Vector3.right * (acrossSize / 2 + rules.clearance) +
				alongLocal * (alongSize / 2 + rules.clearance) + outLocal * (boxDepth / 2));

			if (Physics.CheckBox(center, halfExtents, pose.rotation, rules.blockingLayers,
					QueryTriggerInteraction.Ignore))
				return PlacementVerdict.Obstructed;

			return PlacementVerdict.Fits;
		}

		/// <summary>
		/// Probes a grid across the footprint for the surface, each probe reaching only as far as the
		/// flatness tolerance either side of the aimed point.
		/// </summary>
		/// <param name="restingOffset">Height of the highest supporting point above the aimed one.</param>
		private static bool TryFindSupport(Vector3 center, Vector3 acrossSpan, Vector3 alongSpan, Vector3 outward,
			in PlacementRules rules, float minAlignment, out float restingOffset)
		{
			restingOffset = float.NegativeInfinity;
			int supported = 0;
			float reach = rules.flatnessTolerance;

			for (int i = 0; i < SamplesPerSide; i++)
			for (int j = 0; j < SamplesPerSide; j++)
			{
				float u = i / (SamplesPerSide - 1f) - 0.5f;
				float v = j / (SamplesPerSide - 1f) - 0.5f;
				Vector3 start = center + acrossSpan * u + alongSpan * v + outward * reach;

				if (!Physics.Raycast(start, -outward, out RaycastHit hit, reach * 2, rules.supportLayers,
						QueryTriggerInteraction.Ignore) || Vector3.Dot(hit.normal, outward) < minAlignment)
					continue;

				supported++;
				restingOffset = Mathf.Max(restingOffset, Vector3.Dot(hit.point - center, outward));
			}

			const int sampleCount = SamplesPerSide * SamplesPerSide;
			return supported > 0 && supported >= rules.requiredSupport * sampleCount;
		}

		private static bool IsInMask(int layer, LayerMask mask) => (mask.value & (1 << layer)) != 0;

		private static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
	}
}
