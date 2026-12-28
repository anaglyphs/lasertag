using Anaglyph.Audio;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Walls;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;

namespace Anaglyph.LaserTag
{
	/// <summary>
	/// Attenuates sounds behind cover and positions them along the first visible leg of a detour.
	/// </summary>
	public class EnvSoundRouting : MonoBehaviour, ISoundRouting
	{
		[SerializeField] private float maxRouteMeters = 40f;
		[SerializeField, Min(0.01f)] private float detourMetersForFullMuffle = 8f;
		[SerializeField, Range(0, 1)] private float coverGain = 0.5f;
		[SerializeField, Range(0, 1)] private float coverMuffle = 0.5f;

		private EnvPathField pathField;
		private EnvMesher pathFieldMesher;
		private AudioListener listener;

		private void OnEnable() => AudioPool.Routing = this;

		private void OnDisable()
		{
			if (ReferenceEquals(AudioPool.Routing, this)) AudioPool.Routing = null;
			DisposePathField();
		}

		private void DisposePathField()
		{
			pathField?.Dispose();
			pathField = null;
			pathFieldMesher = null;
		}

		private void Update()
		{
			if (pathFieldMesher != EnvMesher.Instance || !pathFieldMesher)
			{
				DisposePathField();
				if (!EnvMesher.Instance) return;
				pathFieldMesher = EnvMesher.Instance;
				pathField = new EnvPathField(pathFieldMesher, maxRouteMeters);
			}

			if (HasListener()) pathField.Update(listener.transform.position);
		}

		private bool HasListener()
		{
			if (!listener || !listener.isActiveAndEnabled)
				listener = FindAnyObjectByType<AudioListener>();
			return listener && listener.isActiveAndEnabled;
		}

		public bool TryRoute(Vector3 source, out SoundRoute route)
		{
			route = default;
			if (!HasListener()) return false;

			Vector3 origin = listener.transform.position;
			if (!SoundSurfaces.BlocksSource(origin, source, out RaycastHit hit)) return false;

			// The scan can connect both sides of cover without resolving a turn between them.
			route = new SoundRoute { apparentSource = source, gain = coverGain, muffle = coverMuffle };
			float distance = Vector3.Distance(origin, source);
			if (distance >= maxRouteMeters)
			{
				route.muffle = 1;
				return true;
			}

			EnvPathResult result = FindDetour(origin, source, hit, out float routeLength, out Vector3 firstTurn);
			if (result == EnvPathResult.Unreachable)
				route.muffle = 1;
			else if (result == EnvPathResult.Found)
			{
				route.apparentSource = origin + (firstTurn - origin).normalized * routeLength;
				route.muffle = Mathf.Lerp(coverMuffle, 1, (routeLength - distance) / detourMetersForFullMuffle);
			}
			return true;
		}

		private EnvPathResult FindDetour(Vector3 origin, Vector3 source, RaycastHit hit,
			out float length, out Vector3 firstTurn)
		{
			length = 0;
			firstTurn = default;
			if (WallPiece.TryGet(hit.collider, out WallPiece wall) &&
			    TryWallDetour(wall, hit.point, origin, source, out length, out firstTurn))
				return EnvPathResult.Found;

			if (pathField == null) return EnvPathResult.Unknown;
			return pathField.FindDetour(origin, source, SoundSurfaces.Mask, out length, out firstTurn,
				SoundSurfaces.SourceClearance);
		}

		private bool TryWallDetour(WallPiece wall, Vector3 hit, Vector3 origin, Vector3 source,
			out float length, out Vector3 firstTurn)
		{
			const float clearance = 0.02f;
			const float width = MapWalls.Thickness + 2 * clearance;
			length = 0;
			firstTurn = default;
			Vector3 span = Vector3.ProjectOnPlane(wall.ToTop - wall.FromTop, Vector3.up);
			if (span.sqrMagnitude < 1e-8f) return false;

			float along = Vector3.Dot(hit - wall.FromTop, span) / span.sqrMagnitude;
			Vector3 top = Vector3.Lerp(wall.FromTop, wall.ToTop, along);
			Vector3 direction = span.normalized;
			Vector3 side = Vector3.Cross(direction, Vector3.up) * (width * 0.5f);
			if (Vector3.Dot(origin - top, side) < 0) side = -side;

			Vector3 from = wall.FromTop - direction * clearance;
			Vector3 to = wall.ToTop + direction * clearance;
			from.y = to.y = hit.y;
			float shortest = maxRouteMeters;
			Vector3 turn = default;
			ConsiderEdge(top + Vector3.up * clearance);
			ConsiderEdge(from);
			ConsiderEdge(to);
			length = shortest;
			firstTurn = turn;
			return shortest < maxRouteMeters;

			void ConsiderEdge(Vector3 edge)
			{
				Vector3 near = edge + side, far = edge - side;
				float firstLeg = Vector3.Distance(origin, near);
				float candidate = firstLeg + width + Vector3.Distance(far, source);
				if (firstLeg < 0.001f || candidate >= shortest) return;
				if (SoundSurfaces.Blocks(origin, near) || SoundSurfaces.Blocks(near, far) ||
				    SoundSurfaces.BlocksSource(far, source, out _)) return;

				shortest = candidate;
				turn = near;
			}
		}
	}
}
