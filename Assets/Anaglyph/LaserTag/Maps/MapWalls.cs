using System;
using System.Collections.Generic;
using Anaglyph.Netcode.SyncVariables;
using UnityEngine;

namespace Anaglyph.LaserTag.Maps
{
	/// <summary>
	/// Edits the shown map's walls. Drags and pending client edits use a separate preview.
	/// Committing an edit or receiving the host's map replaces the preview.
	/// Edit requests carry the map and its revision, so a request from a previous map is refused.
	/// </summary>
	public sealed class MapWalls
	{
		public const float DefaultHeight = 2f;
		/// <summary>Belly-high: cover to crouch behind and shoot over.</summary>
		public const float ShortHeight = 1.1f;
		public const float Thickness = .1f;

		private enum EditKind : byte { PlaceNode, Join, MoveNode, RemoveNode, RemoveSegment }

		private struct Edit
		{
			public Guid mapId;
			public Guid revision;
			public EditKind kind;
			public int node;
			public int other;
			public int splitFrom;
			public int splitTo;
			public Vector3 position;
			public float height;
		}

		private readonly SpaceManager manager;
		private readonly SyncEvent<Edit> editRequest = new("map.wall.edit", EventRoute.ToAuthority);
		private readonly Map preview = new();
		private bool previewing;
		private bool resolved;
		private readonly Dictionary<int, WallNode> nodes = new();
		private readonly List<(WallSegment segment, WallNode from, WallNode to)> segments = new();

		/// <summary>The shown map's walls changed here, by an edit or by its preview; a newly shown map raises <see cref="SpaceManager.MapChanged"/> instead.</summary>
		public event Action Changed = delegate { };

		public MapWalls(SpaceManager manager) => this.manager = manager;

		public bool CanEdit => manager.Objects.CanEdit;

		private Map Map => previewing ? preview : manager.Map;

		public Dictionary<int, WallNode>.ValueCollection Nodes
		{
			get
			{
				ResolveWalls();
				return nodes.Values;
			}
		}

		public IReadOnlyList<(WallSegment segment, WallNode from, WallNode to)> Segments
		{
			get
			{
				ResolveWalls();
				return segments;
			}
		}

		public void Register()
		{
			editRequest.Register();
			editRequest.Received += OnEditRequested;
		}

		public void Unregister()
		{
			editRequest.Received -= OnEditRequested;
			editRequest.Unregister();
		}

		public void MapReplaced()
		{
			previewing = false;
			resolved = false;
		}

		/// <summary>An id no node of any map is likely to have; the requester picks it, so it can keep building on the node before the host answers.</summary>
		public static int NewNodeId()
		{
			int id;
			do id = UnityEngine.Random.Range(int.MinValue, int.MaxValue);
			while (id == 0);
			return id;
		}

		// ------- queries ---------------------------------------------

		private void ResolveWalls()
		{
			if (resolved) return;
			resolved = true;
			nodes.Clear();
			segments.Clear();
			Map map = Map;
			if (map == null) return;
			foreach (WallNode node in map.wallNodes) nodes[node.id] = node;
			foreach (WallSegment segment in map.wallSegments)
				if (nodes.TryGetValue(segment.from, out WallNode from) && nodes.TryGetValue(segment.to, out WallNode to))
					segments.Add((segment, from, to));
		}

		private void WallsChanged()
		{
			resolved = false;
			Changed.Invoke();
		}

		public bool TryGetNode(int id, out WallNode node)
		{
			ResolveWalls();
			return nodes.TryGetValue(id, out node);
		}

		public bool HasSegments(int node)
		{
			Map map = Map;
			if (map == null) return false;
			foreach (WallSegment segment in map.wallSegments)
				if (segment.Joins(node)) return true;
			return false;
		}

		public bool TryProjectOntoWall(int from, int to, Vector3 hit, out Vector3 foot, out int endpoint)
		{
			foot = default;
			endpoint = 0;
			if (!TryGetNode(from, out WallNode a) || !TryGetNode(to, out WallNode b)) return false;

			// Project in plan so aiming higher on a sloped wall doesn't shift the split.
			Vector2 span = Flat(b.position - a.position);
			float length = span.magnitude;
			if (length < 1e-4f) return false;
			float distance = Vector2.Dot(Flat(hit - a.position), span) / length;
			if (distance <= Thickness / 2) endpoint = from;
			else if (distance >= length - Thickness / 2) endpoint = to;
			foot = endpoint == from ? a.position : endpoint == to ? b.position
				: Vector3.Lerp(a.position, b.position, distance / length);
			return true;
		}

		/// <summary>How far <paramref name="point"/> is from the nearest wall's surface; 0 inside a wall, infinite with none.</summary>
		public float Clearance(Vector3 point)
		{
			ResolveWalls();
			float nearest = float.PositiveInfinity;
			Vector2 p = Flat(point);
			foreach ((WallSegment segment, WallNode from, WallNode to) in segments)
			{
				Vector2 a = Flat(from.position), b = Flat(to.position);
				Vector2 ab = b - a;
				float along = ab.sqrMagnitude > 1e-8f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0;
				float sideways = Mathf.Max(0, Vector2.Distance(p, a + ab * along) - Thickness / 2);
				float foot = Mathf.Lerp(from.position.y, to.position.y, along);
				float upDown = Mathf.Max(0, Mathf.Max(foot - point.y, point.y - (foot + segment.height)));
				nearest = Mathf.Min(nearest, sideways * sideways + upDown * upDown);
				if (nearest == 0) return 0;
			}
			return Mathf.Sqrt(nearest);
		}

		/// <summary>Whether the straight path from <paramref name="start"/> to <paramref name="end"/> passes through the middle of a wall.</summary>
		public bool Crosses(Vector3 start, Vector3 end)
		{
			ResolveWalls();
			Vector2 p = Flat(start), pq = Flat(end) - p;
			foreach ((WallSegment segment, WallNode from, WallNode to) in segments)
			{
				Vector2 a = Flat(from.position), ab = Flat(to.position) - a;
				float denominator = Cross(pq, ab);
				if (Mathf.Abs(denominator) < 1e-8f) continue;
				float alongPath = Cross(a - p, ab) / denominator;
				float alongWall = Cross(a - p, pq) / denominator;
				// walls reach half their thickness past their nodes
				float endReach = Thickness / 2 / ab.magnitude;
				if (alongPath < 0 || alongPath > 1 || alongWall < -endReach || alongWall > 1 + endReach) continue;
				float y = Mathf.Lerp(start.y, end.y, alongPath);
				float foot = Mathf.Lerp(from.position.y, to.position.y, Mathf.Clamp01(alongWall));
				if (y >= foot && y <= foot + segment.height) return true;
			}
			return false;
		}

		private static Vector2 Flat(Vector3 point) => new(point.x, point.z);
		private static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

		// ------- edit requests ---------------------------------------

		/// <summary>Places node <paramref name="id"/>, walled to <paramref name="joinFrom"/> unless that is 0.</summary>
		public bool RequestPlaceNode(int id, Vector3 position, int joinFrom = 0, float height = DefaultHeight) =>
			Request(new Edit { kind = EditKind.PlaceNode, node = id, other = joinFrom, position = position, height = height });

		public bool RequestSplit(int id, int from, int to, Vector3 position, int joinFrom = 0, float height = DefaultHeight) =>
			Request(new Edit
			{
				kind = EditKind.PlaceNode, node = id, other = joinFrom, position = position, height = height,
				splitFrom = from, splitTo = to
			});

		public bool RequestJoin(int a, int b, float height = DefaultHeight) =>
			Request(new Edit { kind = EditKind.Join, node = a, other = b, height = height });

		public bool RequestMoveNode(int id, Vector3 position) =>
			Request(new Edit { kind = EditKind.MoveNode, node = id, position = position });

		/// <summary>Removes the node, its walls, and any neighbor those walls leave standing alone.</summary>
		public bool RequestRemoveNode(int id) =>
			Request(new Edit { kind = EditKind.RemoveNode, node = id });

		/// <summary>Removes the wall, and either end it leaves standing alone.</summary>
		public bool RequestRemoveSegment(int a, int b) =>
			Request(new Edit { kind = EditKind.RemoveSegment, node = a, other = b });

		/// <summary>Shows a node somewhere else until <see cref="RequestMoveNode"/> commits it; nothing is saved or sent.</summary>
		public void PreviewMoveNode(int id, Vector3 position)
		{
			if (!CanEdit || !Space.ValidPosition(position))
			{
				DiscardPreview();
				return;
			}
			BeginPreview();
			if (SetNodePosition(preview, id, position)) WallsChanged();
		}

		private void BeginPreview()
		{
			if (previewing) return;
			previewing = true;
			preview.wallNodes.Clear();
			preview.wallNodes.AddRange(manager.Map.wallNodes);
			preview.wallSegments.Clear();
			preview.wallSegments.AddRange(manager.Map.wallSegments);
			resolved = false;
		}

		private void DiscardPreview()
		{
			if (!previewing) return;
			previewing = false;
			WallsChanged();
		}

		private bool Request(Edit edit)
		{
			if (!CanEdit)
			{
				DiscardPreview();
				return false;
			}
			if (!SyncBus.Active || SyncBus.IsAuthority)
			{
				DiscardPreview();
				if (!Apply(edit)) return false;
				manager.WallsEdited();
				return true;
			}
			edit.mapId = manager.Map.Id;
			edit.revision = manager.MapRevision;
			BeginPreview();
			Apply(edit);
			editRequest.Raise(edit);
			return true;
		}

		private void OnEditRequested(ulong sender, Edit edit)
		{
			if (edit.mapId != (manager.Map?.Id ?? Guid.Empty) || edit.revision != manager.MapRevision || !CanEdit)
			{
				manager.Sync.ReaffirmMap();
				return;
			}
			DiscardPreview();
			if (Apply(edit)) manager.WallsEdited();
			else manager.Sync.ReaffirmMap();
		}

		// ------- the document ----------------------------------------

		private bool Apply(Edit edit)
		{
			Map map = Map;
			if (map == null) return false;
			bool changed = edit.kind switch
			{
				EditKind.PlaceNode => PlaceNode(map, edit),
				EditKind.Join => Join(map, edit.node, edit.other, edit.height),
				EditKind.MoveNode => Space.ValidPosition(edit.position) && SetNodePosition(map, edit.node, edit.position, alwaysCounts: true),
				EditKind.RemoveNode => RemoveNode(map, edit.node),
				EditKind.RemoveSegment => RemoveSegment(map, edit.node, edit.other),
				_ => false
			};
			if (changed) WallsChanged();
			return changed;
		}

		private bool PlaceNode(Map map, Edit edit)
		{
			int id = edit.node;
			int joinFrom = edit.other;
			Vector3 position = edit.position;
			if (id == 0 || !Space.ValidPosition(position) || TryGetNode(id, out _)) return false;
			if (joinFrom != 0 && (!TryGetNode(joinFrom, out _) || !WallSegment.ValidHeight(edit.height))) return false;
			if (edit.splitFrom != 0 || edit.splitTo != 0)
			{
				int index = map.wallSegments.FindIndex(segment => segment.Joins(edit.splitFrom, edit.splitTo));
				if (index < 0 || !TryProjectOntoWall(edit.splitFrom, edit.splitTo, edit.position,
					out position, out int endpoint) || endpoint != 0) return false;

				// Removing a segment separately would prune its endpoints and publish a partial edit.
				WallSegment original = map.wallSegments[index];
				map.wallSegments[index] = new WallSegment { from = original.from, to = id, height = original.height };
				map.wallSegments.Add(new WallSegment { from = id, to = original.to, height = original.height });
				if (original.Joins(joinFrom)) joinFrom = 0;
			}
			map.wallNodes.Add(new WallNode { id = id, position = position });
			if (joinFrom != 0) map.wallSegments.Add(new WallSegment { from = joinFrom, to = id, height = edit.height });
			return true;
		}

		private bool Join(Map map, int a, int b, float height)
		{
			if (a == b || !WallSegment.ValidHeight(height) || !TryGetNode(a, out _) || !TryGetNode(b, out _)) return false;
			foreach (WallSegment segment in map.wallSegments)
				if (segment.Joins(a, b)) return false;
			map.wallSegments.Add(new WallSegment { from = a, to = b, height = height });
			return true;
		}

		// a committed move counts even where its preview already put the node
		private static bool SetNodePosition(Map map, int id, Vector3 position, bool alwaysCounts = false)
		{
			if (map == null) return false;
			for (int i = 0; i < map.wallNodes.Count; i++)
			{
				if (map.wallNodes[i].id != id) continue;
				if (!alwaysCounts && map.wallNodes[i].position == position) return false;
				map.wallNodes[i] = new WallNode { id = id, position = position };
				return true;
			}
			return false;
		}

		private bool RemoveNode(Map map, int id)
		{
			int index = map.wallNodes.FindIndex(node => node.id == id);
			if (index < 0) return false;
			map.wallNodes.RemoveAt(index);
			List<int> neighbors = new();
			for (int i = map.wallSegments.Count - 1; i >= 0; i--)
			{
				WallSegment segment = map.wallSegments[i];
				if (!segment.Joins(id)) continue;
				neighbors.Add(segment.from == id ? segment.to : segment.from);
				map.wallSegments.RemoveAt(i);
			}
			foreach (int neighbor in neighbors) RemoveIfAlone(map, neighbor);
			return true;
		}

		private bool RemoveSegment(Map map, int a, int b)
		{
			int index = map.wallSegments.FindIndex(segment => segment.Joins(a, b));
			if (index < 0) return false;
			map.wallSegments.RemoveAt(index);
			RemoveIfAlone(map, a);
			RemoveIfAlone(map, b);
			return true;
		}

		private void RemoveIfAlone(Map map, int id)
		{
			if (!HasSegments(id)) map.wallNodes.RemoveAll(node => node.id == id);
		}
	}
}
