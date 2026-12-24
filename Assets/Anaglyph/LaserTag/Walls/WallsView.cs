using System.Collections.Generic;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Player;
using UnityEngine;

namespace Anaglyph.LaserTag.Walls
{
	/// <summary>
	/// Shows the shown map's walls: a solid wall per segment, and while the map editor is open a
	/// cylinder per node with a trigger as tall as its walls to point at. Also draws the wall a
	/// placement would add. A dead player does not see the walls, so they can walk straight back to
	/// base; the walls stay solid to shots and blasts.
	/// </summary>
	public class WallsView : MonoBehaviour
	{
		public static WallsView Instance { get; private set; }

		[SerializeField] private Material wallMaterial;
		[SerializeField] private Material nodeMaterial;
		[SerializeField] private Color nodeColor = Color.grey;
		[SerializeField] private Color hoveredNodeColor = Color.white;
		[SerializeField] private Color validPlacementColor = Color.green;
		[SerializeField] private Color invalidPlacementColor = Color.red;
		[SerializeField] private float nodeDiameter = .2f;
		[Tooltip("Radius of a node's trigger: how near the ray must pass to point at it")]
		[SerializeField] private float nodeTouchRadius = .15f;

		// keeps a node's top from flickering against the top of its walls
		private const float NodeRise = .02f;

		private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

		private readonly List<WallPiece> segmentPieces = new();
		private readonly List<WallPiece> nodePieces = new();
		private readonly Dictionary<int, WallNode> nodes = new();
		private readonly Dictionary<int, float> nodeHeights = new();
		private readonly List<(WallSegment segment, WallNode from, WallNode to)> segments = new();
		// each node's walls, counterclockwise seen from above
		private readonly Dictionary<int, List<Spoke>> spokes = new();
		private readonly Stack<List<Spoke>> spareSpokeLists = new();
		private bool dirty = true;
		private bool wallsHidden;

		private MeshFilter previewWall;
		private MeshFilter previewNode;
		private MeshRenderer previewNodeRenderer;

		private Material idleNode, hoveredNode, validPlacement, invalidPlacement;
		// the node each pointer is on
		private readonly Dictionary<object, int> hovers = new();

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => Instance = null;

		private void Awake()
		{
			Instance = this;
			idleNode = NodeMaterial(nodeColor);
			hoveredNode = NodeMaterial(hoveredNodeColor);
			validPlacement = NodeMaterial(validPlacementColor);
			invalidPlacement = NodeMaterial(invalidPlacementColor);
			previewWall = MakeRenderer("Wall Preview", wallMaterial).GetComponent<MeshFilter>();
			previewNode = MakeRenderer("Wall Node Preview", validPlacement).GetComponent<MeshFilter>();
			previewNodeRenderer = previewNode.GetComponent<MeshRenderer>();
			HidePreview();
		}

		private void Start()
		{
			SpaceManager.MapChanged += MarkDirty;
			SpaceManager.SpaceChanged += MarkDirty;
			MapEditor.MapEditor.ActiveChanged += OnEditorActiveChanged;
			if (SpaceManager.Instance != null) SpaceManager.Instance.Walls.Changed += MarkDirty;
		}

		private void OnDestroy()
		{
			SpaceManager.MapChanged -= MarkDirty;
			SpaceManager.SpaceChanged -= MarkDirty;
			MapEditor.MapEditor.ActiveChanged -= OnEditorActiveChanged;
			if (SpaceManager.Instance != null) SpaceManager.Instance.Walls.Changed -= MarkDirty;
			if (Instance == this) Instance = null;
			foreach (MeshFilter filter in GetComponentsInChildren<MeshFilter>(true)) Destroy(filter.sharedMesh);
			Destroy(idleNode);
			Destroy(hoveredNode);
			Destroy(validPlacement);
			Destroy(invalidPlacement);
		}

		private Material NodeMaterial(Color color)
		{
			Material made = new(nodeMaterial);
			color.a *= made.GetColor(BaseColorId).a;
			made.SetColor(BaseColorId, color);
			return made;
		}

		private void MarkDirty() => dirty = true;
		private void OnEditorActiveChanged(bool _) => dirty = true;

		private void LateUpdate()
		{
			bool hide = MainPlayer.Instance != null && !MainPlayer.Instance.IsAlive && !MapEditor.MapEditor.IsActive;
			if (!dirty && hide == wallsHidden) return;
			if (dirty) Rebuild();
			dirty = false;
			wallsHidden = hide;
			foreach (WallPiece piece in segmentPieces) piece.GetComponent<MeshRenderer>().forceRenderingOff = hide;
		}

		// ------- placement preview -----------------------------------

		/// <summary>Draws a new node at <paramref name="at"/>, walled to <paramref name="from"/> when there is one.</summary>
		public void ShowPreview(Vector3? from, Vector3 at, float height)
		{
			ShowPreviewNode(at, height, validPlacement);
			ShowPreviewWall(from, at, height);
		}

		/// <summary>Draws the wall from <paramref name="from"/> to a node already standing at <paramref name="to"/>.</summary>
		public void ShowJoinPreview(Vector3? from, Vector3 to, float height)
		{
			previewNode.gameObject.SetActive(false);
			ShowPreviewWall(from, to, height);
		}

		/// <summary>Draws a node at <paramref name="at"/>, where none can be placed.</summary>
		public void ShowInvalidPreview(Vector3 at, float height)
		{
			ShowPreviewNode(at, height, invalidPlacement);
			previewWall.gameObject.SetActive(false);
		}

		private void ShowPreviewNode(Vector3 at, float height, Material material)
		{
			WallMesh.Cylinder(previewNode.sharedMesh, at, height + NodeRise, nodeDiameter);
			previewNodeRenderer.sharedMaterial = material;
			previewNode.gameObject.SetActive(true);
		}

		private void ShowPreviewWall(Vector3? from, Vector3 at, float height)
		{
			previewWall.gameObject.SetActive(from.HasValue);
			if (from.HasValue) WallMesh.Wall(previewWall.sharedMesh, from.Value, at, height, MapWalls.Thickness);
		}

		public void HidePreview()
		{
			previewNode.gameObject.SetActive(false);
			previewWall.gameObject.SetActive(false);
		}

		// ------- hover -----------------------------------------------

		/// <summary>Highlights the node <paramref name="pointer"/> is on; 0 for none.</summary>
		public void SetHover(object pointer, int node)
		{
			hovers.TryGetValue(pointer, out int previous);
			if (previous == node) return;
			if (node == 0) hovers.Remove(pointer);
			else hovers[pointer] = node;
			foreach (WallPiece piece in nodePieces) ColorNode(piece);
		}

		private void ColorNode(WallPiece piece) =>
			piece.GetComponent<MeshRenderer>().sharedMaterial = hovers.ContainsValue(piece.Node) ? hoveredNode : idleNode;

		// ------- walls -----------------------------------------------

		private void Rebuild()
		{
			Map map = SpaceManager.Instance != null ? SpaceManager.Instance.Map : null;
			nodes.Clear();
			nodeHeights.Clear();
			segments.Clear();
			foreach (List<Spoke> list in spokes.Values)
			{
				list.Clear();
				spareSpokeLists.Push(list);
			}
			spokes.Clear();

			if (map != null)
			{
				foreach (WallNode node in map.wallNodes) nodes[node.id] = node;
				foreach (WallSegment segment in map.wallSegments)
				{
					if (!nodes.TryGetValue(segment.from, out WallNode from) || !nodes.TryGetValue(segment.to, out WallNode to)) continue;
					TallestAt(segment.from, segment.height);
					TallestAt(segment.to, segment.height);
					AddSpoke(segment.from, segments.Count, to.position - from.position);
					AddSpoke(segment.to, segments.Count, from.position - to.position);
					segments.Add((segment, from, to));
				}
			}
			foreach (List<Spoke> list in spokes.Values) list.Sort((x, y) => x.angle.CompareTo(y.angle));

			for (int i = 0; i < segments.Count; i++)
			{
				(WallSegment segment, WallNode from, WallNode to) = segments[i];
				WallPiece piece = Piece(segmentPieces, i, isNode: false);
				piece.Node = 0;
				piece.From = segment.from;
				piece.To = segment.to;
				MeshFilter filter = piece.GetComponent<MeshFilter>();
				WallMesh.Wall(filter.sharedMesh, EndAt(from, i, to.position - from.position), EndAt(to, i, from.position - to.position), segment.height);
				MeshCollider solid = piece.GetComponent<MeshCollider>();
				solid.sharedMesh = null;
				solid.sharedMesh = filter.sharedMesh;
				piece.FitObstacle(from.position, to.position, segment.height);
			}
			Trim(segmentPieces, segments.Count);

			int nodeCount = 0;
			if (MapEditor.MapEditor.IsActive)
			{
				foreach (WallNode node in nodes.Values)
				{
					float height = nodeHeights.TryGetValue(node.id, out float tallest) ? tallest : MapWalls.DefaultHeight;
					WallPiece piece = Piece(nodePieces, nodeCount++, isNode: true);
					piece.Node = node.id;
					ColorNode(piece);
					piece.From = piece.To = 0;
					WallMesh.Cylinder(piece.GetComponent<MeshFilter>().sharedMesh, node.position, height + NodeRise, nodeDiameter);
					CapsuleCollider touch = piece.GetComponent<CapsuleCollider>();
					touch.center = node.position + Vector3.up * (height / 2);
					// the rounded ends go past the walls' height, or the node's top edge could not be pointed at
					touch.height = height + nodeTouchRadius * 2;
				}
			}
			Trim(nodePieces, nodeCount);
		}

		private void TallestAt(int node, float height) =>
			nodeHeights[node] = nodeHeights.TryGetValue(node, out float tallest) ? Mathf.Max(tallest, height) : height;

		private struct Spoke
		{
			public int segment;
			public Vector3 away;
			public float angle;
		}

		private void AddSpoke(int node, int segment, Vector3 away)
		{
			away.y = 0;
			if (away.sqrMagnitude < 1e-8f) return;
			away.Normalize();
			if (!spokes.TryGetValue(node, out List<Spoke> list))
			{
				list = spareSpokeLists.Count > 0 ? spareSpokeLists.Pop() : new List<Spoke>();
				spokes[node] = list;
			}
			list.Add(new Spoke { segment = segment, away = away, angle = Mathf.Atan2(away.z, away.x) });
		}

		// each side of a wall meets the facing side of its neighbour around the node, so walls join flush
		private WallMesh.End EndAt(WallNode node, int segment, Vector3 away)
		{
			const float halfThickness = MapWalls.Thickness / 2;
			if (!spokes.TryGetValue(node.id, out List<Spoke> around) || around.Count < 2)
				return WallMesh.End.Open(node.position, away, halfThickness);

			int index = around.FindIndex(spoke => spoke.segment == segment);
			if (index < 0) return WallMesh.End.Open(node.position, away, halfThickness);

			Spoke self = around[index];
			Spoke next = around[(index + 1) % around.Count];
			Spoke previous = around[(index - 1 + around.Count) % around.Count];
			return new WallMesh.End
			{
				node = node.position,
				left = WallMesh.Miter(self.away, next.away, halfThickness),
				right = WallMesh.Miter(previous.away, self.away, halfThickness),
				pointed = around.Count >= 3,
			};
		}

		private WallPiece Piece(List<WallPiece> pool, int index, bool isNode)
		{
			if (index < pool.Count)
			{
				pool[index].gameObject.SetActive(true);
				return pool[index];
			}

			GameObject made = isNode ? MakeRenderer("Wall Node", idleNode) : MakeRenderer("Wall", wallMaterial);
			if (isNode)
			{
				CapsuleCollider touch = made.AddComponent<CapsuleCollider>();
				touch.isTrigger = true;
				touch.direction = 1;
				touch.radius = nodeTouchRadius;
			}
			else
			{
				made.layer = LayerMask.NameToLayer(WallPiece.SolidLayerName);
				made.AddComponent<MeshCollider>();
			}

			WallPiece piece = made.AddComponent<WallPiece>();
			pool.Add(piece);
			return piece;
		}

		private static void Trim(List<WallPiece> pool, int used)
		{
			for (int i = used; i < pool.Count; i++) pool[i].gameObject.SetActive(false);
		}

		// meshes are built in world space
		private GameObject MakeRenderer(string objectName, Material material)
		{
			GameObject made = new(objectName);
			made.layer = gameObject.layer;
			made.transform.SetParent(transform, false);
			made.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
			made.AddComponent<MeshFilter>().sharedMesh = new Mesh { name = objectName };
			made.AddComponent<MeshRenderer>().sharedMaterial = material;
			return made;
		}
	}
}
