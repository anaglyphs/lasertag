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
			floorGuide = BuildChevrons(path.corners, homeBase.Team);
		}

		private static Mesh BuildChevrons(Vector3[] corners, byte team)
		{
			const float spacing = 0.6f;
			int[] chevronIndices = { 0, 1, 2, 2, 1, 3, 2, 3, 4, 4, 3, 5 };
			// Interleave both colors wherever the routes share a corridor.
			float distance = team == Teams.Blue ? spacing * 0.75f : spacing * 0.25f;
			List<Vector3> vertices = new();
			List<int> triangles = new();
			for (int i = 1; i < corners.Length; i++)
			{
				Vector3 segment = corners[i] - corners[i - 1];
				float length = segment.magnitude;
				Vector3 forward = segment.normalized;
				Vector3 right = Vector3.Cross(Vector3.up, forward).normalized * 0.15f;
				for (; distance < length; distance += spacing)
				{
					Vector3 center = corners[i - 1] + forward * distance;
					if (NavMesh.SamplePosition(center, out NavMeshHit surface, 0.5f, NavMesh.AllAreas))
						center.y = surface.position.y;
					center.y += 0.035f;

					foreach (int index in chevronIndices)
						triangles.Add(vertices.Count + index);

					Vector3 tail = center - forward * 0.06f;
					Vector3 tip = center + forward * 0.06f;
					Vector3 halfStroke = forward * 0.04f;
					vertices.Add(tail - right - halfStroke);
					vertices.Add(tail - right + halfStroke);
					vertices.Add(tip - halfStroke);
					vertices.Add(tip + halfStroke);
					vertices.Add(tail + right - halfStroke);
					vertices.Add(tail + right + halfStroke);
				}
				distance -= length;
			}

			if (vertices.Count == 0) return null;
			Mesh mesh = new() { name = "Base floor guide" };
			mesh.SetVertices(vertices);
			mesh.SetTriangles(triangles, 0);
			mesh.UploadMeshData(true);
			return mesh;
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
					indicators.DrawMesh(mainCamera, floorGuide, guideMaterial, Matrix4x4.identity, color);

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
