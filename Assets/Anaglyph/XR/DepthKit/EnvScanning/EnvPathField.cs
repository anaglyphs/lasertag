using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

namespace Anaglyph.XR.DepthKit.EnvScanning
{
	public enum EnvPathResult
	{
		/// <summary>The search doesn't cover the point or has no usable turn.</summary>
		Unknown,
		/// <summary>The scanned empty space holds no route within the length limit.</summary>
		Unreachable,
		Found
	}

	/// <summary>
	/// Shortest routes through the scanned empty space from one origin to everywhere, over
	/// the <see cref="ChunkPortalStore"/> graph: a route enters each chunk component at the
	/// centre of the face area it shares with the one before. Unscanned chunks are open.
	/// A Burst job rebuilds the graph and searches whenever the portals change or the
	/// origin moves; queries read the last finished search
	/// </summary>
	public sealed class EnvPathField : IDisposable
	{
		// past this many chunk cells in the box, nothing is searched
		private const int MaxCells = 1 << 16;

		private static readonly ProfilerMarker QueryMarker = new("EnvPathField.FindPath");

		private readonly EnvMesher mesher;
		private readonly float maxLength;
		private readonly float originMoveToRefresh;
		private readonly float minSecondsBetweenSearches;

		private SearchResult front = new(), back = new();
		private Scratch scratch = new();
		private JobHandle search;
		private bool searching;

		private int searchedRevision = -1;
		private float3 searchedOrigin;
		private float lastSearchTime = float.NegativeInfinity;

		private NativeArray<uint> floodMasks = new(ChunkPortals.ComponentWords, Allocator.Persistent);
		private NativeArray<int> floodFound = new(1, Allocator.Persistent);

		public EnvPathField(EnvMesher mesher, float maxLength, float originMoveToRefresh = 0.25f,
			float minSecondsBetweenSearches = 0.1f)
		{
			this.mesher = mesher;
			this.maxLength = maxLength;
			this.originMoveToRefresh = originMoveToRefresh;
			this.minSecondsBetweenSearches = minSecondsBetweenSearches;
		}

		public void Dispose()
		{
			search.Complete();
			front.Dispose();
			back.Dispose();
			scratch.Dispose();
			floodMasks.Dispose();
			floodFound.Dispose();
		}

		/// <summary>Call every frame: picks up a finished search and starts one when due.</summary>
		public void Update(Vector3 origin)
		{
			if (searching)
			{
				if (!search.IsCompleted) return;
				search.Complete();
				searching = false;
				(front, back) = (back, front);
			}

			EnvScanner scanner = EnvScanner.Instance;
			if (!mesher || !scanner) return;

			ChunkPortalStore portals = mesher.Portals;
			bool due = portals.Revision != searchedRevision ||
			           math.distance(origin, searchedOrigin) > originMoveToRefresh;
			if (!due || Time.unscaledTime - lastSearchTime < minSecondsBetweenSearches) return;

			using AndroidTrace trace = new("EnvPathField.Schedule");
			int3 originCoord = scanner.WorldPosToChunkCoord(origin);
			int originComponent = ComponentAt(scanner, origin);
			back.clearedCount = mesher.ChunksClearedCount;
			JobHandle build = new BuildGraphJob
			{
				slotOfChunk = portals.SlotOfChunk,
				masks = portals.Masks,
				componentCounts = portals.ComponentCounts,
				chunkOfSlot = portals.ChunkOfSlot,
				tableDims = scanner.ChunkTableDims,
				chunkSize = scanner.ChunkWorldSizeDim,
				voxSize = scanner.VoxSize,
				originOffset = scanner.OriginOffset,
				origin = origin,
				originCoord = originCoord,
				maxLength = maxLength,
				box = back.box,
				nodeBase = back.nodeBase,
				slots = scratch.slots,
				edges = scratch.edges
			}.Schedule();
			portals.AddReader(build);

			// Only graph construction reads the live scan. Mesh publication can overlap the search.
			search = new SearchJob
			{
				origin = origin,
				originCoord = originCoord,
				originComponent = originComponent,
				maxLength = maxLength,
				box = back.box,
				nodeBase = back.nodeBase,
				dist = back.dist,
				parent = back.parent,
				arrival = back.arrival,
				edges = scratch.edges,
				edgeStart = scratch.edgeStart,
				sortedEdges = scratch.sortedEdges,
				heap = scratch.heap
			}.Schedule(build);
			JobHandle.ScheduleBatchedJobs();

			searching = true;
			searchedRevision = portals.Revision;
			searchedOrigin = origin;
			lastSearchTime = Time.unscaledTime;
		}

		// Surfaces scanned from only one side can face away from either end.
		public static bool TryGetBlocker(Vector3 from, Vector3 to, int obstacleMask, out RaycastHit hit) =>
			Physics.Linecast(from, to, out hit, obstacleMask, QueryTriggerInteraction.Ignore) ||
			Physics.Linecast(to, from, out hit, obstacleMask, QueryTriggerInteraction.Ignore);

		public EnvPathResult FindDetour(Vector3 origin, Vector3 target, int obstacleMask,
			out float length, out Vector3 firstTurn, float targetClearance = 0)
		{
			using AndroidTrace trace = new("EnvPathField.FindPath");
			using ProfilerMarker.AutoScope scope = QueryMarker.Auto();

			length = 0;
			firstTurn = target;

			EnvScanner scanner = EnvScanner.Instance;
			if (!mesher || !scanner || !front.box.IsCreated || front.clearedCount != mesher.ChunksClearedCount)
				return EnvPathResult.Unknown;

			int3 boxMin = front.box[0], boxDims = front.box[1];
			int3 local = scanner.WorldPosToChunkCoord(target) - boxMin;
			if (math.any(local < 0) || math.any(local >= boxDims)) return EnvPathResult.Unknown;

			int cell = local.x + boxDims.x * (local.y + boxDims.y * local.z);
			int firstNode = front.nodeBase[cell];
			int count = front.nodeBase[cell + 1] - firstNode;

			// the target's own component; a solid voxel, or one whose components changed
			// since the search, tries them all
			int component = ComponentAt(scanner, target);
			int from = 0, to = count;
			if (component >= 0 && component < count) (from, to) = (component, component + 1);

			float3 t = target;
			int best = -1;
			float bestLength = float.PositiveInfinity;
			for (int k = from; k < to; k++)
			{
				int node = firstNode + k;
				if (float.IsPositiveInfinity(front.dist[node])) continue;
				float l = front.dist[node] + math.distance(front.arrival[node], t);
				if (l >= bestLength) continue;
				bestLength = l;
				best = node;
			}

			if (best < 0 || bestLength > maxLength) return EnvPathResult.Unreachable;

			// Only the scan contributes graph edges. Check each remaining leg against
			// current obstacles and take the furthest turn visible from the live origin.
			Vector3 next = target;
			for (int step = best; front.parent[step] >= 0; step = front.parent[step])
			{
				Vector3 turn = front.arrival[step];
				if (step == best) next = Vector3.MoveTowards(target, turn, targetClearance);
				if (TryGetBlocker(turn, next, obstacleMask, out _)) return EnvPathResult.Unknown;
				next = turn;
				if ((turn - origin).sqrMagnitude < 1e-6f || TryGetBlocker(origin, turn, obstacleMask, out _)) continue;

				firstTurn = turn;
				length = Vector3.Distance(origin, turn) + (bestLength - front.dist[step]);
				return length <= maxLength ? EnvPathResult.Found : EnvPathResult.Unreachable;
			}

			return EnvPathResult.Unknown;
		}

		// the component of its chunk a point is in: 0 for an unscanned chunk, -1 when the
		// point reads as solid or its pocket reaches no face
		private int ComponentAt(EnvScanner scanner, float3 pos)
		{
			int3 coord = scanner.WorldPosToChunkCoord(pos);
			int chunkIndex = scanner.ChunkCoordToChunkIndex(coord);
			if (chunkIndex < 0) return 0;

			ChunkPortalStore portals = mesher.Portals;
			int slot = portals.SlotOf(chunkIndex);
			if (slot == ChunkPortalStore.OpenSlot) return 0;
			if (!mesher.TryGetChunk(chunkIndex, out Chunk chunk) || !chunk.voxelSignBits.IsCreated) return -1;

			float3 corner = scanner.ChunkCoordToCornerWorldPos(coord);
			int3 voxel = math.clamp((int3)math.floor((pos - corner) / scanner.VoxSize), 1, ChunkPortals.Span);

			new ChunkPortals.ContainingComponentJob
			{
				solidBits = chunk.voxelSignBits,
				voxel = voxel,
				masks = floodMasks,
				found = floodFound
			}.Run();

			if (floodFound[0] == 0) return -1;
			return ChunkPortals.MatchComponent(floodMasks, portals.Masks, ChunkPortalStore.MaskOffset(slot, 0),
				portals.ComponentCount(slot));
		}

		private sealed class SearchResult : IDisposable
		{
			public int clearedCount = -1;
			// box min, box dims
			public NativeArray<int3> box = new(2, Allocator.Persistent);

			// per cell, its first node; one past the last cell, the node count
			public NativeList<int> nodeBase = new(Allocator.Persistent);
			public NativeList<float> dist = new(Allocator.Persistent);
			public NativeList<int> parent = new(Allocator.Persistent);
			public NativeList<float3> arrival = new(Allocator.Persistent);

			public void Dispose()
			{
				box.Dispose();
				nodeBase.Dispose();
				dist.Dispose();
				parent.Dispose();
				arrival.Dispose();
			}
		}

		private sealed class Scratch : IDisposable
		{
			public NativeList<int> slots = new(Allocator.Persistent);
			public NativeList<Edge> edges = new(Allocator.Persistent);
			public NativeList<int> edgeStart = new(Allocator.Persistent);
			public NativeList<Edge> sortedEdges = new(Allocator.Persistent);
			public NativeList<HeapItem> heap = new(Allocator.Persistent);

			public void Dispose()
			{
				slots.Dispose();
				edges.Dispose();
				edgeStart.Dispose();
				sortedEdges.Dispose();
				heap.Dispose();
			}
		}

		private struct Edge
		{
			public int from, to;
			public float3 waypoint;
		}

		private struct HeapItem
		{
			public float dist;
			public int node;
		}

		[BurstCompile]
		private struct BuildGraphJob : IJob
		{
			[ReadOnly] public NativeHashMap<int, int> slotOfChunk;
			[ReadOnly] public NativeArray<uint> masks;
			[ReadOnly] public NativeArray<int> componentCounts;
			[ReadOnly] public NativeArray<int> chunkOfSlot;

			public int3 tableDims;
			public float chunkSize;
			public float voxSize;
			public float3 originOffset;

			public float3 origin;
			public int3 originCoord;
			public float maxLength;

			public NativeArray<int3> box;
			public NativeList<int> nodeBase;
			public NativeList<int> slots;
			public NativeList<Edge> edges;

			public void Execute()
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				FixedString64Bytes traceName = "EnvPathField.BuildGraph";
				using AndroidTrace trace = new(ref traceName.ElementAt(0));
#endif
				int3 min = originCoord, max = originCoord;
				for (int slot = 0; slot < chunkOfSlot.Length; slot++)
				{
					int chunkIndex = chunkOfSlot[slot];
					if (chunkIndex < 0) continue;
					int3 c = IndexToCoord(chunkIndex);
					min = math.min(min, c);
					max = math.max(max, c);
				}

				// Every waypoint on a usable route is within maxLength of the origin.
				// Face centres can lie half a voxel outside their logical chunk.
				float radius = math.max(0f, maxLength) + voxSize;
				min = math.max(min, WorldToCoord(origin - radius));
				max = math.min(max, WorldToCoord(origin + radius));
				int3 dims = max - min + 1;
				box[0] = min;
				if ((long)dims.x * dims.y * dims.z > MaxCells) dims = 0;
				box[1] = dims;
				int cells = dims.x * dims.y * dims.z;

				nodeBase.ResizeUninitialized(cells + 1);
				slots.ResizeUninitialized(cells);
				int nodes = 0;
				for (int cell = 0; cell < cells; cell++)
				{
					nodeBase[cell] = nodes;
					int slot = SlotOf(min + CellToLocal(cell, dims));
					slots[cell] = slot;
					nodes += componentCounts[slot];
				}
				nodeBase[cells] = nodes;

				BuildEdges(min, dims, cells, radius * radius);
			}

			private void BuildEdges(int3 min, int3 dims, int cells, float radiusSquared)
			{
				edges.Clear();
				for (int cell = 0; cell < cells; cell++)
				{
					int3 local = CellToLocal(cell, dims);
					int3 coord = min + local;
					float3 corner = CoordToCorner(coord) + voxSize;
					float3 nearest = math.clamp(origin, corner, corner + chunkSize);
					if (math.distancesq(origin, nearest) > radiusSquared) continue;
					int slot = slots[cell];
					int count = componentCounts[slot];

					// each shared face once, from its lower side: +X, +Y, +Z
					for (int axis = 0; axis < 3; axis++)
					{
						int face = axis * 2 + 1;
						int3 nLocal = local + ChunkPortals.FaceSteps[face];
						if (nLocal[axis] >= dims[axis]) continue;

						int3 nCoord = min + nLocal;
						int nCell = LocalToCell(nLocal, dims);
						int nSlot = slots[nCell];
						int nCount = componentCounts[nSlot];
						float3 faceCorner = CoordToCorner(nCoord);

						for (int i = 0; i < count; i++)
						{
							int a = ChunkPortalStore.MaskOffset(slot, i) + face * ChunkPortals.Span;
							if (!ChunkPortals.Any(masks, a)) continue;

							for (int j = 0; j < nCount; j++)
							{
								int b = ChunkPortalStore.MaskOffset(nSlot, j) + (face ^ 1) * ChunkPortals.Span;
								float2 rowAndBit = new((ChunkPortals.Span - 1) * 0.5f);
								if ((slot != ChunkPortalStore.OpenSlot || nSlot != ChunkPortalStore.OpenSlot) &&
									!ChunkPortals.SharedCentroid(masks, a, masks, b, out rowAndBit)) continue;

								float3 waypoint = FacePoint(faceCorner, axis, rowAndBit);
								int u = nodeBase[cell] + i, v = nodeBase[nCell] + j;
								edges.Add(new Edge { from = u, to = v, waypoint = waypoint });
								edges.Add(new Edge { from = v, to = u, waypoint = waypoint });
							}
						}
					}
				}
			}

			// a face's (row, bit) mean to world: X faces are rows of z, bits of y; Y faces
			// rows of z, bits of x; Z faces rows of y, bits of x. Mask index i is voxel i + 1,
			// and the face sits between the lower chunk's last voxel and the upper's first
			private float3 FacePoint(float3 upperCorner, int axis, float2 rowAndBit)
			{
				float3 voxel = axis switch
				{
					0 => new float3(0.5f, rowAndBit.y + 1, rowAndBit.x + 1),
					1 => new float3(rowAndBit.y + 1, 0.5f, rowAndBit.x + 1),
					_ => new float3(rowAndBit.y + 1, rowAndBit.x + 1, 0.5f)
				};
				return upperCorner + voxel * voxSize;
			}

			private int SlotOf(int3 coord)
			{
				if (math.any(coord < 0) || math.any(coord >= tableDims)) return ChunkPortalStore.OpenSlot;
				int index = coord.x + coord.y * tableDims.x + coord.z * tableDims.x * tableDims.y;
				return slotOfChunk.TryGetValue(index, out int slot) ? slot : ChunkPortalStore.OpenSlot;
			}

			// mirror EnvScanner's chunk addressing
			private int3 IndexToCoord(int index) => new(
				index % tableDims.x,
				index / tableDims.x % tableDims.y,
				index / (tableDims.x * tableDims.y));

			private int3 WorldToCoord(float3 world) =>
				(int3)math.floor((world - originOffset) / chunkSize) + tableDims / 2;

			private float3 CoordToCorner(int3 coord) =>
				(float3)(coord - tableDims / 2) * chunkSize - voxSize + originOffset;

			private static int3 CellToLocal(int cell, int3 dims) =>
				new(cell % dims.x, cell / dims.x % dims.y, cell / (dims.x * dims.y));
		}

		[BurstCompile]
		private struct SearchJob : IJob
		{
			public float3 origin;
			public int3 originCoord;
			public int originComponent;
			public float maxLength;

			[ReadOnly] public NativeArray<int3> box;
			[ReadOnly] public NativeList<int> nodeBase;
			public NativeList<float> dist;
			public NativeList<int> parent;
			public NativeList<float3> arrival;

			[ReadOnly] public NativeList<Edge> edges;
			public NativeList<int> edgeStart;
			public NativeList<Edge> sortedEdges;
			public NativeList<HeapItem> heap;

			public void Execute()
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				FixedString64Bytes traceName = "EnvPathField.Search";
				using AndroidTrace trace = new(ref traceName.ElementAt(0));
#endif
				int nodes = nodeBase[nodeBase.Length - 1];
				dist.ResizeUninitialized(nodes);
				parent.ResizeUninitialized(nodes);
				arrival.ResizeUninitialized(nodes);
				for (int n = 0; n < nodes; n++)
				{
					dist[n] = float.PositiveInfinity;
					parent[n] = -1;
				}

				if (nodes == 0) return;

				// edges grouped by their first node
				edgeStart.ResizeUninitialized(nodes + 1);
				for (int n = 0; n <= nodes; n++) edgeStart[n] = 0;
				for (int e = 0; e < edges.Length; e++) edgeStart[edges[e].from + 1]++;
				for (int n = 0; n < nodes; n++) edgeStart[n + 1] += edgeStart[n];
				sortedEdges.ResizeUninitialized(edges.Length);
				// Consume each range from its end so ties keep encounter order without a second cursor array.
				for (int e = edges.Length - 1; e >= 0; e--)
				{
					Edge edge = edges[e];
					int end = edgeStart[edge.from + 1] - 1;
					sortedEdges[end] = edge;
					edgeStart[edge.from + 1] = end;
				}
				for (int n = 0; n < nodes; n++) edgeStart[n] = edgeStart[n + 1];
				edgeStart[nodes] = edges.Length;

				heap.Clear();
				int originCell = LocalToCell(originCoord - box[0], box[1]);
				int first = nodeBase[originCell], count = nodeBase[originCell + 1] - first;
				for (int k = 0; k < count; k++)
				{
					if (originComponent >= 0 && originComponent < count && k != originComponent) continue;
					dist[first + k] = 0;
					arrival[first + k] = origin;
					Push(new HeapItem { dist = 0, node = first + k });
				}

				while (heap.Length > 0)
				{
					HeapItem item = Pop();
					int u = item.node;
					if (item.dist > dist[u]) continue;

					float3 at = arrival[u];
					for (int e = edgeStart[u]; e < edgeStart[u + 1]; e++)
					{
						Edge edge = sortedEdges[e];
						float d = item.dist + math.distance(at, edge.waypoint);
						if (d > maxLength || d >= dist[edge.to]) continue;

						dist[edge.to] = d;
						parent[edge.to] = u;
						arrival[edge.to] = edge.waypoint;
						Push(new HeapItem { dist = d, node = edge.to });
					}
				}
			}

			private void Push(HeapItem item)
			{
				heap.Add(item);
				int i = heap.Length - 1;
				while (i > 0)
				{
					int up = (i - 1) / 2;
					if (heap[up].dist <= item.dist) break;
					heap[i] = heap[up];
					i = up;
				}

				heap[i] = item;
			}

			private HeapItem Pop()
			{
				HeapItem top = heap[0];
				HeapItem last = heap[heap.Length - 1];
				heap.RemoveAt(heap.Length - 1);
				int count = heap.Length;
				if (count == 0) return top;

				int i = 0;
				while (true)
				{
					int child = i * 2 + 1;
					if (child >= count) break;
					if (child + 1 < count && heap[child + 1].dist < heap[child].dist) child++;
					if (last.dist <= heap[child].dist) break;
					heap[i] = heap[child];
					i = child;
				}

				heap[i] = last;
				return top;
			}
		}

		private static int LocalToCell(int3 local, int3 dims) => local.x + dims.x * (local.y + dims.y * local.z);
	}
}
