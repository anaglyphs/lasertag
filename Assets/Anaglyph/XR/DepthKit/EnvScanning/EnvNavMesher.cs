using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.AI;

namespace Anaglyph.XR.DepthKit.EnvScanning
{
	/// <summary>
	/// Builds and incrementally updates a runtime NavMesh from <see cref="EnvMesher"/> chunk meshes
	/// </summary>
	public class EnvNavMesher : MonoBehaviour
	{
		public static EnvNavMesher Instance { get; private set; }

		[SerializeField] private int agentTypeID;
		// [SerializeField] private float agentRadius;
		// [SerializeField] private float agentHeight;
		// [SerializeField] private float agentSlope;
		// [SerializeField] private float agentClimb;
		// [SerializeField] private float ledgeDropHeight;
		// [SerializeField] private float maxJumpAcrossDistance;
		
		[SerializeField] private int navMeshArea;

		// A bake left to its own devices takes every job worker, and physics blocks waiting for a
		// free worker before it can schedule its own jobs — which reads as a PxScene.simulate spike
		[SerializeField] private int maxJobWorkers = 1;

		// How long the loop idles before looking for scan changes again
		[SerializeField] private float secondsBetweenChecks = 1f;

		// Slack around the tiles an update rebuilds, so they land strictly inside the bounds
		[SerializeField] private float boundsPadding = 1f;

		// Widest region a single update may rebuild, in tiles per axis. Chunks scanned far apart
		// are spread over several updates instead of merged into one region spanning the space
		// between them
		[SerializeField] private int maxUpdateTilesPerAxis = 4;

		/// <summary>
		/// Invoked after each NavMesh update completes
		/// </summary>
		public event Action Updated = delegate { };

		public NavMeshData Data { get; private set; }
		public bool IsBaking { get; private set; }

		// The source list has to stay complete and in a stable order between updates for Unity to
		// work out which parts of the NavMesh changed, so a chunk keeps its slot for its lifetime
		private readonly List<NavMeshBuildSource> sources = new();
		private readonly List<Bounds?> sourceGeometry = new();
		private readonly Dictionary<int, int> chunkSourceIndices = new();

		private readonly Dictionary<int, Bounds> dirtyChunks = new();
		private readonly List<(int index, Bounds geometry)> bakingChunks = new();

		private NavMeshDataInstance dataInstance;
		private CancellationTokenSource loopCancelSrc;
		private EnvMesher envMesher;

		private void Awake()
		{
			Instance = this;
		}

		private void Start()
		{
			envMesher = EnvMesher.Instance;
			envMesher.ChunksCleared += HandleClear;

			Begin();
		}

		private void OnEnable()
		{
			if (didStart) Begin();
		}

		private void Begin()
		{
			envMesher.ChunkMeshUpdated += HandleChunkMeshUpdate;

			// meshing that happened while disabled was never reported, and a chunk first meshed
			// back then isn't in the source list at all, so every chunk is taken in from scratch
			foreach (Chunk chunk in envMesher.ChunksList)
				MarkChunkDirty(chunk);

			CreateData();
			StartUpdateLoop();
		}

		private void OnDisable()
		{
			loopCancelSrc?.Cancel();
			CancelBake();

			if (envMesher)
				envMesher.ChunkMeshUpdated -= HandleChunkMeshUpdate;
		}

		private void OnDestroy()
		{
			if (envMesher)
				envMesher.ChunksCleared -= HandleClear;

			DestroyData();
		}

		private void HandleClear()
		{
			loopCancelSrc?.Cancel();
			CancelBake();

			// the chunks these point at are about to be destroyed
			sources.Clear();
			sourceGeometry.Clear();
			chunkSourceIndices.Clear();
			dirtyChunks.Clear();
			bakingChunks.Clear();

			DestroyData();

			if (!isActiveAndEnabled) return;

			CreateData();
			StartUpdateLoop();
		}

		private void CreateData()
		{
			if (Data != null) return;

			Data = new NavMeshData(agentTypeID) { name = "Environment NavMesh" };
			dataInstance = NavMesh.AddNavMeshData(Data);
		}

		private void DestroyData()
		{
			if (Data == null) return;

			if (dataInstance.valid)
				dataInstance.Remove();

			Destroy(Data);
			Data = null;
		}

		private void CancelBake()
		{
			if (!IsBaking) return;

			NavMeshBuilder.Cancel(Data);
			foreach ((int index, Bounds geometry) in bakingChunks) QueueGeometry(index, geometry);
			bakingChunks.Clear();
			IsBaking = false;
		}

		private void HandleChunkMeshUpdate(Chunk chunk) => MarkChunkDirty(chunk);

		/// <summary>
		/// Queues a chunk into the next NavMesh update. Locally meshed chunks are picked up
		/// automatically — meshes applied from anywhere else have to be marked through here.
		/// </summary>
		public void MarkChunkDirty(Chunk chunk)
		{
			EnvScanner scanner = EnvScanner.Instance;
			if (!scanner || chunk.chunkIndex < 0 || chunk.chunkIndex >= scanner.ChunkTableLength) return;

			if (!chunkSourceIndices.TryGetValue(chunk.chunkIndex, out int sourceIndex))
			{
				sourceIndex = sources.Count;
				chunkSourceIndices.Add(chunk.chunkIndex, sourceIndex);
				sources.Add(default);
				sourceGeometry.Add(null);
			}

			// a chunk that meshed to nothing keeps its slot, but as a zero-size box: the
			// builder rejects an empty mesh and warns about it on every bake
			sources[sourceIndex] = chunk.meshIsPopulated
				? new NavMeshBuildSource
				{
					shape = NavMeshBuildSourceShape.Mesh,
					sourceObject = chunk.mesh,
					transform = chunk.transform.localToWorldMatrix,
					area = navMeshArea
				}
				: new NavMeshBuildSource
				{
					shape = NavMeshBuildSourceShape.Box,
					size = Vector3.zero,
					transform = chunk.transform.localToWorldMatrix,
					area = navMeshArea
				};

			// A removed obstacle can reopen a route on the other side of the seam.
			if (sourceGeometry[sourceIndex] is { } previous) QueueGeometry(chunk.chunkIndex, previous);
			sourceGeometry[sourceIndex] = chunk.meshIsPopulated ? chunk.meshRenderer.bounds : null;
			if (sourceGeometry[sourceIndex] is { } current) QueueGeometry(chunk.chunkIndex, current);
		}

		private void QueueGeometry(int index, Bounds geometry)
		{
			if (dirtyChunks.TryGetValue(index, out Bounds pending)) geometry.Encapsulate(pending);
			dirtyChunks[index] = geometry;
		}

		private void StartUpdateLoop()
		{
			loopCancelSrc?.Cancel();
			loopCancelSrc = new CancellationTokenSource();

			RunUpdateLoop(loopCancelSrc.Token).RunUntilCancelled();
		}

		private async Awaitable RunUpdateLoop(CancellationToken ctkn)
		{
			while (!ctkn.IsCancellationRequested)
			{
				// walking dirties chunks faster than one bake a second can take them in, and a
				// backlog only ever grows, so bakes run back to back until the scan is caught up
				if (dirtyChunks.Count == 0)
				{
					await Awaitable.WaitForSecondsAsync(secondsBetweenChecks, ctkn);
					continue;
				}

				await Bake(ctkn);

				await Awaitable.NextFrameAsync(ctkn);
			}
		}

		private async Awaitable Bake(CancellationToken ctkn)
		{
			NavMeshBuildSettings settings = BuildSettings();

			if (!TryTakeDirtyBounds(settings, out Bounds bounds)) return;

			IsBaking = true;

			try
			{
				using AndroidTrace.Latency latency = new("EnvNavMesher.Bake latency");
				AsyncOperation bake = NavMeshBuilder.UpdateNavMeshDataAsync(Data, settings, sources, bounds);

				// do NOT cancel until the bake is done — Data is destroyed on cancellation
				// ReSharper disable once MethodSupportsCancellation
				while (!bake.isDone) await Awaitable.NextFrameAsync();
			}
			finally
			{
				if (!ctkn.IsCancellationRequested) IsBaking = false;
			}

			ctkn.ThrowIfCancellationRequested();

			Updated.Invoke();
		}

		/// <summary>
		/// Bakes at the scan resolution. Each tile lines up with one logical chunk when the
		/// scanner has no horizontal offset.
		/// </summary>
		private NavMeshBuildSettings BuildSettings()
		{
			NavMeshBuildSettings settings = NavMesh.GetSettingsByID(agentTypeID);
			settings.maxJobWorkers = (uint)Mathf.Max(1, maxJobWorkers);

			float chunkSize = EnvMesher.ChunkWorldSize.x;
			int voxelsPerChunk = Mathf.Max(1, Mathf.RoundToInt(chunkSize / EnvScanner.Instance.VoxSize));

			settings.overrideVoxelSize = true;
			settings.voxelSize = chunkSize / voxelsPerChunk;
			settings.overrideTileSize = true;
			settings.tileSize = voxelsPerChunk;

			// tiles the bounds don't reach keep the geometry they were baked with, so an
			// update only has to describe the region that actually changed
			settings.preserveTilesOutsideBounds = true;

			return settings;
		}

		/// <summary>
		/// Drains as many dirty chunks as fit within <see cref="maxUpdateTilesPerAxis"/> of each
		/// other into one region, leaving the rest for the following update
		/// </summary>
		private bool TryTakeDirtyBounds(NavMeshBuildSettings settings, out Bounds bounds)
		{
			using AndroidTrace trace = new("EnvNavMesher.CollectDirtyBounds");
			float tileWorldSize = settings.tileSize * settings.voxelSize;
			float clearance = settings.agentRadius + settings.voxelSize;

			bounds = default;
			bakingChunks.Clear();
			foreach ((int chunkIndex, Bounds geometry) in dirtyChunks)
			{
				Bounds chunkBounds = GetDirtyBounds(chunkIndex, geometry, clearance, tileWorldSize);

				if (bakingChunks.Count > 0)
				{
					Bounds merged = bounds;
					merged.Encapsulate(chunkBounds);

					if (TilesAcross(merged.size.x, tileWorldSize) > maxUpdateTilesPerAxis ||
					    TilesAcross(merged.size.z, tileWorldSize) > maxUpdateTilesPerAxis)
						continue;

					bounds = merged;
				}
				else bounds = chunkBounds;

				bakingChunks.Add((chunkIndex, geometry));
			}

			if (bakingChunks.Count == 0) return false;
			foreach ((int index, Bounds _) in bakingChunks) dirtyChunks.Remove(index);

			float padding = Mathf.Max(0f, boundsPadding);
			EncapsulateColumnHeights(ref bounds, clearance + padding);
			bounds.Expand(padding * 2f);

			// bounds are local to the NavMeshData, which is never moved off the world origin
			return true;
		}

		/// <summary>
		/// The transform includes a one-voxel apron. Start at the logical corner and cover
		/// whole neighbouring tiles only where the mesh or agent clearance reaches them.
		/// </summary>
		private static Bounds GetDirtyBounds(int index, Bounds geometry, float clearance, float tileWorldSize)
		{
			EnvScanner scanner = EnvScanner.Instance;
			int3 coord = scanner.ChunkIndexToChunkCoord(index) - scanner.ChunkTableDims / 2;
			Vector3 corner = (float3)coord * scanner.ChunkWorldSizeDim + scanner.OriginOffset;
			Vector3 margin = new(clearance, 0, clearance);
			Vector3 min = Vector3.Min(corner, geometry.min - margin);
			Vector3 max = Vector3.Max(corner + EnvMesher.ChunkWorldSize, geometry.max + margin);

			min.x = Mathf.Floor(min.x / tileWorldSize) * tileWorldSize;
			min.z = Mathf.Floor(min.z / tileWorldSize) * tileWorldSize;
			max.x = Mathf.Ceil(max.x / tileWorldSize) * tileWorldSize;
			max.z = Mathf.Ceil(max.z / tileWorldSize) * tileWorldSize;

			Bounds snapped = new();
			snapped.SetMinMax(min, max);

			return snapped;
		}

		private static int TilesAcross(float size, float tileWorldSize)
		{
			return Mathf.RoundToInt(size / tileWorldSize);
		}

		/// <summary>
		/// Stretches bounds vertically over every chunk standing in the same tiles. A tile spans
		/// the full height of the space it covers, so rebuilding one from bounds that reach only
		/// part of that height drops the navmesh of everything scanned above or below.
		/// </summary>
		private void EncapsulateColumnHeights(ref Bounds bounds, float margin)
		{
			Vector3 min = bounds.min;
			Vector3 max = bounds.max;

			foreach (Bounds? geometry in sourceGeometry)
			{
				if (geometry is not { } chunkBounds) continue;

				if (chunkBounds.max.x < min.x - margin || chunkBounds.min.x > max.x + margin) continue;
				if (chunkBounds.max.z < min.z - margin || chunkBounds.min.z > max.z + margin) continue;

				min.y = Mathf.Min(min.y, chunkBounds.min.y);
				max.y = Mathf.Max(max.y, chunkBounds.max.y);
			}

			bounds.SetMinMax(min, max);
		}
	}
}
