using System.Collections.Generic;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.Rendering;
using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.AI;

namespace Anaglyph.LaserTag.Objects.Gameplay.Base
{
	/// <summary>Shows the base beacon and a fixed floor route for players choosing a team.</summary>
	[DefaultExecutionOrder(99999)]
	public class BaseLocationIndicator : MonoBehaviour
	{
		private const float flashesPerSecond = 0.8f;
		private const float minFlashAlpha = 0.5f;
		private const float GuideStartGap = 0.1f;
		private const float GuideClearance = 0.65f;
		private const float GuideWidth = 0.22f;
		private const float GuideRepeatLength = 2 * GuideWidth;

		private Camera mainCamera;
		private Base homeBase;
		private SpriteRenderer[] sprites;
		private MatchReferee referee;
		private EnvNavMesher navMesher;
		private int scanMask;
		private NavMeshPath path;
		private Mesh floorGuide;
		private Material guideMaterial;
		private IndicatorRenderer indicators;

		private void Awake()
		{
			homeBase = GetComponentInParent<Base>();
			sprites = GetComponentsInChildren<SpriteRenderer>(true);
		}

		private void Start()
		{
			referee = MatchReferee.Instance;
			navMesher = EnvNavMesher.Instance;
			scanMask = LayerMask.GetMask(EnvMesher.EnvironmentMeshLayerName);
			Subscribe();
		}

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			mainCamera = Camera.main;
			referee.BaseGuideOriginChanged += HandleGuideOriginChange;
			HandleGuideOriginChange();
		}

		private void OnDisable()
		{
			if (!didStart) return;
			referee.BaseGuideOriginChanged -= HandleGuideOriginChange;
			ClearGuide();
		}

		private void ClearGuide()
		{
			navMesher.Updated -= TryBuildGuide;
			Destroy(floorGuide);
			floorGuide = null;
		}

		private void HandleGuideOriginChange()
		{
			ClearGuide();
			if (!referee.BaseGuideOrigin.HasValue) return;

			// The scanner may still be building the tiles between the player and this base.
			navMesher.Updated += TryBuildGuide;
			TryBuildGuide();
		}

		private void TryBuildGuide()
		{
			Vector3 head = referee.BaseGuideOrigin.Value;
			Vector3 feet = Physics.Raycast(head, Vector3.down, out RaycastHit floor, 2.5f, scanMask,
				QueryTriggerInteraction.Ignore) ? floor.point : head + Vector3.down * 1.6f;

			if (!NavMesh.SamplePosition(feet, out NavMeshHit start, 0.75f, NavMesh.AllAreas) ||
			    !NavMesh.SamplePosition(homeBase.transform.position, out NavMeshHit end, 0.9f, NavMesh.AllAreas))
				return;

			path ??= new NavMeshPath();
			if (!NavMesh.CalculatePath(start.position, end.position, NavMesh.AllAreas, path) ||
			    path.status != NavMeshPathStatus.PathComplete)
				return;

			navMesher.Updated -= TryBuildGuide;
			indicators ??= new IndicatorRenderer();
			guideMaterial = Resources.Load<Material>("Indicators/FloorGuide");
			floorGuide = BuildRibbon(path.corners, homeBase.Team);
		}

		private static List<Vector3> RelaxPath(Vector3[] corners)
		{
			List<Vector3> points = new();
			for (int i = 1; i < corners.Length; i++)
			{
				Vector3 start = corners[i - 1];
				Vector3 end = corners[i];
				int steps = Mathf.CeilToInt(Vector3.Distance(start, end) / 0.45f);
				for (int step = 0; step < steps; step++)
					points.Add(Vector3.Lerp(start, end, (float)step / steps));
			}
			if (corners.Length > 0) points.Add(corners[^1]);

			for (int pass = 0; pass < 6; pass++)
			{
				bool moved = false;
				for (int i = 1; i < points.Count - 1; i++)
				{
					Vector3 previous = points[i - 1];
					Vector3 current = points[i];
					Vector3 next = points[i + 1];
					Vector3 right = Vector3.Cross(Vector3.up, next - previous).normalized;
					float shift = (Clearance(current, right) - Clearance(current, -right)) * 0.5f;
					Vector3 midpoint = (previous + next) * 0.5f;
					Vector3 target = Vector3.Lerp(current, midpoint, 0.5f) + right * shift;
					if ((target - current).sqrMagnitude < 0.0001f) continue;

					// Both adjoining segments must stay walkable as the bend moves.
					if (!NavMesh.SamplePosition(target, out NavMeshHit hit, 0.25f, NavMesh.AllAreas) ||
					    NavMesh.Raycast(hit.position, previous, out _, NavMesh.AllAreas) ||
					    NavMesh.Raycast(hit.position, next, out _, NavMesh.AllAreas))
						continue;

					points[i] = hit.position;
					moved = true;
				}
				if (!moved) break;
			}
			return points;
		}

		private static float Clearance(Vector3 point, Vector3 direction)
		{
			// A distant wall should have no influence in open space.
			if (!NavMesh.Raycast(point, point + direction * GuideClearance, out NavMeshHit edge, NavMesh.AllAreas))
				return GuideClearance;

			return Mathf.Clamp(Vector3.Dot(edge.position - point, direction), 0, GuideClearance);
		}

		private static Mesh BuildRibbon(Vector3[] corners, byte team)
		{
			List<Vector3> points = RelaxPath(corners);
			float gap = GuideStartGap;
			int first = 0;
			while (first + 1 < points.Count)
			{
				float length = Vector3.Distance(points[first], points[first + 1]);
				if (length > gap) break;
				gap -= length;
				first++;
			}
			if (first + 1 >= points.Count) return null;
			points[first] = Vector3.MoveTowards(points[first], points[first + 1], gap);

			List<Vector3> vertices = new();
			List<Vector2> uvs = new();
			List<int> triangles = new();
			float distance = 0;
			for (int i = first; i < points.Count; i++)
			{
				Vector3 point = points[i];
				Vector3 edge = RightEdge(points, i, first);
				if (i > first) distance += Vector3.Distance(points[i - 1], point);

				// Each team uses one side of the route so shared stretches show both colors.
				int left = vertices.Count;
				vertices.Add(OnFloor(team == Teams.Blue ? point : point - edge));
				vertices.Add(OnFloor(team == Teams.Blue ? point + edge : point));
				float v = distance / GuideRepeatLength;
				uvs.Add(new Vector2(0, v));
				uvs.Add(new Vector2(1, v));

				if (left > 0)
					AddQuad(left - 2, left, left + 1, left - 1);
			}

			Mesh mesh = new() { name = "Base floor guide" };
			mesh.SetVertices(vertices);
			mesh.SetUVs(0, uvs);
			mesh.SetTriangles(triangles, 0);
			mesh.UploadMeshData(true);
			return mesh;

			void AddQuad(int a, int b, int c, int d)
			{
				// A tight bend can make the quad concave. Use the diagonal that stays inside.
				Vector3 diagonal = vertices[c] - vertices[a];
				if (Vector3.Cross(vertices[b] - vertices[a], diagonal).y < 0 ||
				    Vector3.Cross(diagonal, vertices[d] - vertices[a]).y < 0)
					(a, b, c, d) = (b, c, d, a);

				triangles.Add(a);
				triangles.Add(b);
				triangles.Add(c);
				triangles.Add(a);
				triangles.Add(c);
				triangles.Add(d);
			}
		}

		private static Vector3 OnFloor(Vector3 point)
		{
			if (NavMesh.SamplePosition(point, out NavMeshHit surface, 0.5f, NavMesh.AllAreas))
				point.y = surface.position.y;
			return point + Vector3.up * 0.035f;
		}

		private static Vector3 RightEdge(List<Vector3> points, int i, int first)
		{
			Vector3 incoming = i > first ? points[i] - points[i - 1] : Vector3.zero;
			Vector3 outgoing = i + 1 < points.Count ? points[i + 1] - points[i] : Vector3.zero;
			incoming.y = outgoing.y = 0;
			Vector3 before = Vector3.Cross(Vector3.up, incoming.normalized);
			Vector3 after = Vector3.Cross(Vector3.up, outgoing.normalized);
			if (before == Vector3.zero) return after * GuideWidth;
			if (after == Vector3.zero) return before * GuideWidth;

			// Limit the miter so the inside edge cannot fold back on short segments.
			Vector3 right = (before + after).normalized;
			float width = GuideWidth / Mathf.Max(0.5f, Vector3.Dot(right, before));
			float inset = Mathf.Abs(Vector3.Dot(right, incoming.normalized));
			float limit = Mathf.Min(incoming.magnitude, outgoing.magnitude) * 0.45f;
			return right * (width * inset > limit ? limit / inset : width);
		}

		// Polled rather than event-driven because the local player can spawn, change
		// team, and die at any time, and the match state changes independently.
		private bool ShouldShow(out Color color)
		{
			color = Color.white;

			PlayerAvatar local = PlayerAvatar.Local;
			if (local == null || !local.HasSpatialPresence)
				return false;

			// teamless players need to find a base to join one
			if (local.Team == 0)
			{
				color = Teams.Colors[homeBase.Team];
				return MatchReferee.State is MatchState.Mustering or MatchState.Playing;
			}

			// Guide assigned players home until they reach a friendly base for mustering.
			bool needsToMuster = MatchReferee.State == MatchState.Mustering && !local.IsInFriendlyBase;

			// White also stays visible through the red filter over a dead player's vision.
			return local.Team == homeBase.Team && (needsToMuster || !local.IsAlive);
		}

		private void LateUpdate()
		{
			bool show = ShouldShow(out Color color);

			if (show)
			{
				if (floorGuide && PlayerAvatar.Local.Team == 0)
				{
					Vector2 scroll = Vector2.down * Mathf.Repeat(Time.time, 1f);
					indicators.DrawMesh(mainCamera, floorGuide, guideMaterial, Matrix4x4.identity, color,
						textureOffset: scroll);
				}

				bool phase = Mathf.Repeat(Time.time * flashesPerSecond, 1f) > 0.5f;
				color.a = phase ? minFlashAlpha : 1;
			}

			foreach (SpriteRenderer sprite in sprites)
			{
				sprite.enabled = show;
				sprite.color = color;
			}

			if (show && mainCamera != null)
				transform.LookAt(mainCamera.transform);
		}
	}
}
