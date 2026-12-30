using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anaglyph.Debugging;
using Meshia.MeshSimplification;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Serialization;

namespace Anaglyph.XR.DepthKit.EnvScanning
{
	/// <summary>
	/// Instantiates and meshes visible chunks from <see cref="EnvScanner"/>
	/// </summary>
	public class EnvMesher : MonoBehaviour
	{
		public static EnvMesher Instance { get; private set; }

		public const string EnvironmentMeshLayerName = "EnvironmentMesh";
		private LayerMask envMeshLayerMask;

		[SerializeField] private GameObject chunkPrefab;
		[SerializeField] private int numMeshWorkers = 2;

		[FormerlySerializedAs("meshSweptVoxelsThreshold")]
		[SerializeField] private int meshFlippedVoxelsThreshold = 10;

		// How far an existing surface must move past a voxel to exceed sensor noise.
		[SerializeField] private float voxelSignDeadbandMeters = 0.04f;

		// the GPU change sum moves with every step of sensor noise, so nearly every visible
		// chunk "changes" each scan. a chunk is only read back once its sum has moved this
		// far since it was last checked, or once recheckSeconds have passed with any change,
		// so small changes that add up are still meshed eventually
		[SerializeField] private uint minChangeSumToCheck = 512;
		[SerializeField] private float recheckSeconds = 2f;

		// a queued chunk waiting this long is taken before more changed ones, so the chunks
		// in view, re-queued with big changes every scan, can't starve the rest
		[SerializeField] private float maxQueueWaitSeconds = 1f;

		[SerializeField] private UniversalRendererData rendererData;

		// hide, per camera, the chunks the scanned surfaces hide from it; see ChunkOcclusionCuller
		[SerializeField] private bool occlusionCulling = true;
		// meters the culling frustum is pushed out by, so it never falls inside what is drawn
		[SerializeField] private float occlusionFrustumMargin = 0.25f;
		private ChunkOcclusionCuller occlusionCuller;
		public ChunkOcclusionCuller OcclusionCuller => occlusionCuller;

		/// <summary>
		/// Whether chunks hidden behind scanned surfaces are skipped per camera. Turn it off
		/// for a view that sees through those surfaces, or the chunks behind them vanish.
		/// </summary>
		public bool OcclusionCulling
		{
			get => occlusionCulling;
			set
			{
				occlusionCulling = value;
				if (value && isActiveAndEnabled && didStart)
					occlusionCuller ??= new ChunkOcclusionCuller(this, envMeshLayerMask, occlusionFrustumMargin);
				else if (!value)
				{
					occlusionCuller?.Dispose();
					occlusionCuller = null;
				}
			}
		}

		/// <summary>The empty space each meshed chunk opens onto its neighbours, for the culler and path queries.</summary>
		public ChunkPortalStore Portals { get; private set; }

		[Header("Mesh decimation options")] public MeshSimplificationTarget decimationTarget = new()
		{
			Kind = MeshSimplificationTargetKind.ScaledTotalError,
			Value = 0.5f
		};

		public MeshSimplifierOptions decimationOptions = new()
		{
			EnableSmartLink = false,
			MinNormalDot = 0.8f,
			PreserveBorderEdges = true,
			PreserveSurfaceCurvature = false,
			UseBarycentricCoordinateInterpolation = false,
			VertexLinkDistance = 0.0001f,
			VertexLinkMinNormalDot = 0.95f,
			VertexLinkColorDistance = 0.01f,
			VertexLinkUvDistance = 0.001f
		};

		/// <summary>
		/// Invoked when a chunk's mesh has finished meshing, decimating and cooking, and
		/// <see cref="Chunk.mesh"/> is the new one. <see cref="Chunk.voxelSignBits"/> is up to
		/// date when this fires.
		/// </summary>
		public event Action<Chunk> ChunkMeshUpdated = delegate { };

		/// <summary>Every chunk is about to be destroyed: the scan was cleared.</summary>
		public event Action ChunksCleared = delegate { };
		public int ChunksClearedCount => chunksClearedCount;

		private readonly Dictionary<int, Chunk> chunks = new();
		private readonly List<Chunk> chunksList = new();
		public IReadOnlyList<Chunk> ChunksList => chunksList;
		// the workers run on the main thread between awaits, so a plain list will do
		private readonly List<Chunk> meshQueue = new();
		// Atlas slots are stable until clear. A failed read leaves these counters untouched.
		private uint[] seenChanges;
		private readonly List<(int index, float distance)> unbuilt = new();
		private readonly Dictionary<int, uint> unbuiltChanges = new();
		private bool sortUnbuilt;
		private readonly List<Chunk> recheckList = new();
		private SemaphoreSlim mesherSemaphore;
		private CancellationTokenSource workerCancelSrc;
		private JobHandle lastSimplification;

		private bool busy = false;

		public static Vector3 ChunkWorldSize { get; private set; }
		public static Vector3 ChunkWorldSizeHalf { get; private set; }

		private void Awake()
		{
			Instance = this;
			Portals = new ChunkPortalStore();
			envMeshLayerMask = LayerMask.GetMask(EnvironmentMeshLayerName);

			// hide EnvironmentMesh layer from rendering in normal camera
			SetChunksVisible(false);
		}

		private void Start()
		{
			ChunkWorldSize = EnvScanner.Instance.ChunkWorldSizeDim * Vector3.one;
			ChunkWorldSizeHalf = ChunkWorldSize / 2f;

			seenChanges = new uint[EnvScanner.Instance.MaxNumChunks];
			EnvScanner.Instance.Cleared += ClearChunks;

			Begin();
		}

		private static readonly int debugMeshOpacityID = Shader.PropertyToID("agDebugMeshOpacity");
		private static float debugMeshOpacity = 0.2f;

		/// <summary>
		/// Opacity of the debug meshes (the chunks and anything else drawn with the debug
		/// mesh shaders) over passthrough or a phone's camera image.
		/// </summary>
		public static float DebugMeshOpacity
		{
			get => debugMeshOpacity;
			set
			{
				debugMeshOpacity = Mathf.Clamp01(value);
				Shader.SetGlobalFloat(debugMeshOpacityID, debugMeshOpacity);
			}
		}

		// globals do not survive entering play mode, so it is pushed again each run
		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void InitDebugMeshOpacity() => DebugMeshOpacity = debugMeshOpacity;

		/// <summary>Whether the chunk meshes are drawn (the debug mesh draw mode).</summary>
		public bool ChunksVisible { get; private set; }
		public event Action<bool> ChunksVisibleChanged = delegate { };

		private Material chunkMaterialOverride;
		private Material previewMaterial;
		private Material ActiveChunkMaterial => !ChunksVisible && previewMaterial ? previewMaterial : chunkMaterialOverride;

		public void SetChunkPreview(Material material)
		{
			if (previewMaterial == material) return;
			previewMaterial = material;
			if (ChunksVisible) return;

			ApplyChunkMaterial();
			SetChunkLayerRendered(previewMaterial != null);
		}

		/// <summary>
		/// Overrides the material used to render all existing and future chunk meshes.
		/// Pass null to restore the chunk prefab's default material.
		/// </summary>
		public void SetChunkMaterial(Material material)
		{
			chunkMaterialOverride = material;
			ApplyChunkMaterial();
		}

		private void ApplyChunkMaterial()
		{
			Material target = ActiveChunkMaterial;
			if (!target) target = chunkPrefab.GetComponent<MeshRenderer>().sharedMaterial;

			foreach (Chunk chunk in chunksList)
				if (chunk && chunk.meshRenderer)
					chunk.meshRenderer.sharedMaterial = target;
		}

		public void SetChunksVisible(bool visible)
		{
			SetChunkLayerRendered(visible || previewMaterial != null);
			if (ChunksVisible == visible) return;

			ChunksVisible = visible;
			if (previewMaterial) ApplyChunkMaterial();
			ChunksVisibleChanged.Invoke(visible);
		}

		private void SetChunkLayerRendered(bool rendered)
		{
			if (rendered)
			{
				rendererData.prepassLayerMask |= envMeshLayerMask;
				rendererData.opaqueLayerMask |= envMeshLayerMask;
				rendererData.transparentLayerMask |= envMeshLayerMask;
			}
			else
			{
				rendererData.prepassLayerMask &= ~envMeshLayerMask;
				rendererData.opaqueLayerMask &= ~envMeshLayerMask;
				rendererData.transparentLayerMask &= ~envMeshLayerMask;
			}
		}

		private void OnEnable()
		{
			if (didStart) Begin();
		}

		private void Update()
		{
			CreateNearbyChunks();
			RecheckHeldChunks();

			if (!AnaglyphDebugging.DebugMode) return;
			foreach (Chunk chunk in chunksList)
				chunk.DrawDebug();
		}

		private void HoldForRecheck(Chunk chunk, uint changeSum)
		{
			chunk.seenChangeSum = changeSum;
			if (chunk.awaitingRecheck) return;
			chunk.awaitingRecheck = true;
			recheckList.Add(chunk);
		}

		private void RecheckHeldChunks()
		{
			if (recheckList.Count == 0) return;
			using AndroidTrace trace = new("EnvMesher.RecheckHeldChunks");
			float now = Time.unscaledTime;
			for (int i = recheckList.Count - 1; i >= 0; i--)
			{
				Chunk chunk = recheckList[i];

				// a worker has it; what it read may predate the change seen, so wait for its commit
				if (chunk && chunk.dirty) continue;

				if (chunk && chunk.seenChangeSum != chunk.lastMeshingChangeSum)
				{
					// A chunk read can be newer than its last counter report. A backwards
					// delta looks enormous after unsigned subtraction and can wait for a refresh.
					uint change = unchecked(chunk.seenChangeSum - chunk.lastMeshingChangeSum);
					if (now - chunk.lastQueuedTime < recheckSeconds &&
					    (change < minChangeSumToCheck || change > int.MaxValue)) continue;
					QueueForMeshing(chunk, chunk.seenChangeSum, change);
				}

				if (chunk) chunk.awaitingRecheck = false;
				recheckList[i] = recheckList[^1];
				recheckList.RemoveAt(recheckList.Count - 1);
			}
		}

		private void Begin()
		{
			EnvScanner.Instance.Updated += OnScanUpdate;
			EnvScanner.Instance.ChunkUploaded += OnChunkUploaded;

			if (occlusionCulling)
				occlusionCuller ??= new ChunkOcclusionCuller(this, envMeshLayerMask, occlusionFrustumMargin);

			StartWorkers();
			OnScanUpdate();
		}

		private void CreateNearbyChunks()
		{
			if (unbuilt.Count == 0) return;
			using AndroidTrace trace = new("EnvMesher.CreateNearbyChunks");
			if (sortUnbuilt)
			{
				unbuilt.Sort((a, b) => b.distance.CompareTo(a.distance));
				sortUnbuilt = false;
			}

			int budget = math.max(1, numMeshWorkers * 2);
			while (unbuilt.Count != 0 && budget-- > 0)
			{
				int index = unbuilt[^1].index;
				unbuilt.RemoveAt(unbuilt.Count - 1);
				uint change = unbuiltChanges[index];
				unbuiltChanges.Remove(index);
				QueueForMeshing(GetOrCreateChunk(index), change, uint.MaxValue);
			}
		}

		private void OnDisable()
		{
			workerCancelSrc?.Cancel();

			occlusionCuller?.Dispose();
			occlusionCuller = null;

			if (EnvScanner.Instance)
			{
				EnvScanner.Instance.Updated -= OnScanUpdate;
				EnvScanner.Instance.ChunkUploaded -= OnChunkUploaded;
			}
		}

		private void OnChunkUploaded(int index) => OnScanUpdate();

		private void QueueForMeshing(Chunk chunk, uint workToken, uint priority)
		{
			chunk.pendingMeshingChangeSum = workToken;
			chunk.seenChangeSum = workToken;
			chunk.meshPriority = priority;
			chunk.dirty = true;
			chunk.lastQueuedTime = Time.unscaledTime;
			meshQueue.Add(chunk);
			mesherSemaphore.Release();
		}

		// the chunk whose odometer moved the most: a moved wall ahead of noise. once anything
		// has waited too long, the one that waited longest
		private bool TryTakeMostChanged(out Chunk chunk)
		{
			chunk = null;
			int best = -1, oldest = -1;
			for (int i = 0; i < meshQueue.Count; i++)
			{
				if (best < 0 || meshQueue[i].meshPriority > meshQueue[best].meshPriority)
					best = i;
				if (oldest < 0 || meshQueue[i].lastQueuedTime < meshQueue[oldest].lastQueuedTime)
					oldest = i;
			}

			if (best < 0) return false;

			if (Time.unscaledTime - meshQueue[oldest].lastQueuedTime > maxQueueWaitSeconds)
				best = oldest;

			chunk = meshQueue[best];
			meshQueue[best] = meshQueue[^1];
			meshQueue.RemoveAt(meshQueue.Count - 1);
			return true;
		}

		private void OnDestroy()
		{
			if (Instance == this) Instance = null;
			workerCancelSrc?.Dispose();
			// the masks are written into the renderer asset, which ships with the layer hidden
			SetChunkLayerRendered(false);
			Portals.Dispose();

			if (EnvScanner.Instance)
				EnvScanner.Instance.Cleared -= ClearChunks;
		}

		private void ClearChunks()
		{
			using AndroidTrace trace = new("EnvMesher.ClearChunks");
			chunksClearedCount++;
			ChunksCleared.Invoke();

			workerCancelSrc?.Cancel();

			foreach (Chunk chunk in chunks.Values)
				Destroy(chunk.gameObject);

			chunks.Clear();
			chunksList.Clear();
			meshQueue.Clear();
			unbuilt.Clear();
			unbuiltChanges.Clear();
			Array.Clear(seenChanges, 0, seenChanges.Length);
			recheckList.Clear();
			Portals.Clear();

			if (isActiveAndEnabled)
				StartWorkers();
		}

		// frames (local and remote) can land faster than a readback round-trips. one
		// missed update is caught up after the readback in flight
		private bool updatePending;
		private int chunksClearedCount;

		private void OnScanUpdate()
		{
			updatePending = true;
			if (!busy) ReadChangesAsync().RunUntilCancelled();
		}

		private async Awaitable ReadChangesAsync()
		{
			busy = true;
			EnvScanner scanner = EnvScanner.Instance;
			try
			{
				while (this && isActiveAndEnabled && scanner && scanner.LiveVolume != null && updatePending)
				{
					updatePending = false;
					int clearedCount = chunksClearedCount;
					EnvScanner.ChunkStates states = await scanner.ReadbackStates(scanner.LiveVolume);
					if (!this || !isActiveAndEnabled || !scanner || clearedCount != chunksClearedCount) continue;
					if (!states.Valid)
					{
						// A last, stationary scan may never deliver another update.
						updatePending = true;
						await Awaitable.WaitForSecondsAsync(0.25f, destroyCancellationToken);
						continue;
					}

					QueueChanges(scanner, states);
				}
			}
			finally
			{
				busy = false;
			}
		}

		private void QueueChanges(EnvScanner scanner, EnvScanner.ChunkStates states)
		{
			using AndroidTrace trace = new("EnvMesher.QueueChangedChunks");
			float now = Time.unscaledTime;
			float3 eye = MainXRRig.Camera ? MainXRRig.Camera.transform.position : transform.position;
			for (int i = 0; i < states.count; i++)
			{
				uint changeSum = states.changeSums[i];
				if (changeSum == seenChanges[i]) continue;
				seenChanges[i] = changeSum;

				int index = states.chunks[i];
				if (!chunks.TryGetValue(index, out Chunk chunk))
				{
					if (!unbuiltChanges.ContainsKey(index))
					{
						float3 center = scanner.ChunkCoordToCornerWorldPos(scanner.ChunkIndexToChunkCoord(index)) +
							scanner.ChunkWorldSizeDim * 0.5f + scanner.VoxSize;
						unbuilt.Add((index, math.distancesq(center, eye)));
						sortUnbuilt = true;
					}
					unbuiltChanges[index] = changeSum;
					continue;
				}

				if (changeSum == chunk.lastMeshingChangeSum) continue;
				uint changeSinceMesh = unchecked(changeSum - chunk.lastMeshingChangeSum);
				if (chunk.dirty || (changeSinceMesh < minChangeSumToCheck && now - chunk.lastQueuedTime < recheckSeconds))
				{
					HoldForRecheck(chunk, changeSum);
					continue;
				}

				QueueForMeshing(chunk, changeSum, changeSinceMesh);
			}
		}

		public bool TryGetChunk(int chunkIndex, out Chunk chunk)
		{
			return chunks.TryGetValue(chunkIndex, out chunk);
		}

		public Chunk GetOrCreateChunk(int chunkIndex)
		{
			if (TryGetChunk(chunkIndex, out Chunk chunk))
				return chunk;

			using AndroidTrace trace = new("EnvMesher.CreateChunk");
			EnvScanner scanner = EnvScanner.Instance;
			int3 chunkCoord = scanner.ChunkIndexToChunkCoord(chunkIndex);
			float3 newChunkPos = scanner.ChunkCoordToCornerWorldPos(chunkCoord);

			GameObject g = Instantiate(chunkPrefab, newChunkPos, Quaternion.identity, transform);
			g.name = "Chunk " + chunkIndex;
			chunk = g.GetComponent<Chunk>();
			Material material = ActiveChunkMaterial;
			if (material) chunk.meshRenderer.sharedMaterial = material;
			chunk.meshCollider.enabled = false;
			chunk.chunkIndex = chunkIndex;
			chunks.Add(chunkIndex, chunk);
			chunksList.Add(chunk);

			return chunk;
		}

		private void StartWorkers()
		{
			workerCancelSrc?.Cancel();
			workerCancelSrc?.Dispose();
			workerCancelSrc = new CancellationTokenSource();
			mesherSemaphore = new SemaphoreSlim(meshQueue.Count);

			for (int i = 0; i < numMeshWorkers; i++)
				_ = RunMesherWorker(mesherSemaphore, workerCancelSrc.Token);
		}

		private bool IsCurrentChunkWork(Chunk chunk, uint pendingChangeSum)
		{
			return chunk != null &&
			       chunks.TryGetValue(chunk.chunkIndex, out Chunk currentChunk) &&
			       ReferenceEquals(currentChunk, chunk) &&
			       chunk.dirty &&
			       chunk.pendingMeshingChangeSum == pendingChangeSum;
		}

		// meshedChangeSum: the odometer the meshed data was read with. Change after it isn't
		// in the mesh, so the scanner's next report queues the chunk again for it
		private bool CommitChunkWork(Chunk chunk, uint pendingChangeSum, uint meshedChangeSum)
		{
			if (!IsCurrentChunkWork(chunk, pendingChangeSum)) return false;

			chunk.lastMeshingChangeSum = meshedChangeSum;
			chunk.dirty = false;
			return true;
		}

		private void AbortChunkWork(Chunk chunk, uint pendingChangeSum)
		{
			if (!IsCurrentChunkWork(chunk, pendingChangeSum)) return;

			// The completed change sum stays untouched and the scanner won't report this
			// change again, so the chunk is held until the work is queued once more.
			chunk.pendingMeshingChangeSum = chunk.lastMeshingChangeSum;
			chunk.dirty = false;
			if (!chunk.awaitingRecheck) HoldForRecheck(chunk, pendingChangeSum);
		}

		private void RememberMeshedSurface(Chunk chunk, NativeArray<uint> updatedSignBits,
			NativeArray<uint> surface, NativeArray<uint> portalMasks, int portalComponents)
		{
			if (!chunk.voxelSignBits.IsCreated)
			{
				chunk.voxelSignBits = new NativeArray<uint>(updatedSignBits.Length, Allocator.Persistent);
				chunk.surfaceBits = new NativeArray<uint>(surface.Length, Allocator.Persistent);
			}

			chunk.voxelSignBits.CopyFrom(updatedSignBits);
			chunk.surfaceBits.CopyFrom(surface);
			chunk.portalRevision++;
			Portals.Set(chunk.chunkIndex, portalMasks, portalComponents);
		}

		private const int VoxelsPerSignWord = 32;

		/// <summary>Counts stable sign changes and newly exposed or lost surfaces away from existing edges.</summary>
		[BurstCompile]
		private struct VoxelSignBitsJob : IJob, IDisposable
		{
			[ReadOnly] private NativeArray<EnvScanner.Voxel> voxels;
			[ReadOnly] private NativeArray<uint> previous;
			[ReadOnly] private NativeArray<uint> previousSurface;
			private readonly sbyte deadband;
			private readonly int dim;
			private NativeArray<uint> positive;
			private NativeArray<uint> negative;
			public NativeArray<uint> surface;
			public NativeArray<uint> signBits;
			[WriteOnly] private NativeReference<int> changes;

			public VoxelSignBitsJob(int dim, sbyte deadband)
			{
				this.dim = dim;
				this.deadband = deadband;
				voxels = default;
				previous = default;
				previousSurface = default;
				int words = dim * dim * dim / VoxelsPerSignWord;
				positive = new NativeArray<uint>(words, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				negative = new NativeArray<uint>(words, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				surface = new NativeArray<uint>(words, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				signBits = new NativeArray<uint>(words, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				changes = new NativeReference<int>(Allocator.Persistent);
			}

			public void Dispose()
			{
				positive.Dispose();
				negative.Dispose();
				surface.Dispose();
				signBits.Dispose();
				changes.Dispose();
			}

			public int Check(Chunk chunk, NativeArray<EnvScanner.Voxel> data, NativeArray<uint> empty)
			{
				using AndroidTrace trace = new("EnvMesher.UpdateVoxelSignBits");
				voxels = data;
				previous = chunk.voxelSignBits.IsCreated ? chunk.voxelSignBits : empty;
				previousSurface = chunk.surfaceBits.IsCreated ? chunk.surfaceBits : empty;
				this.Run();
				return changes.Value;
			}

			public void Execute()
			{
				for (int word = 0; word < signBits.Length; word++)
				{
					uint solid = 0, front = 0, back = 0, keep = 0;
					for (int bit = 0; bit < VoxelsPerSignWord; bit++)
					{
						sbyte value = voxels[word * VoxelsPerSignWord + bit].value;
						uint mask = 1u << bit;
						if (value < -deadband) solid |= mask;
						if (value <= deadband) keep |= mask;
						if (value < 0) back |= mask;
						else if (value < sbyte.MaxValue) front |= mask;
					}
					signBits[word] = solid | (previous[word] & keep);
					negative[word] = back;
					positive[word] = front;
				}

				// The two faces of thin cover can share a negative voxel. Track the
				// nonnegative endpoints separately, excluding +127 as NetMesher does.
				for (int word = 0; word < surface.Length; word++)
					surface[word] = positive[word] == 0 ? 0 : positive[word] & Neighbors(negative, word);

				int signChanges = 0, surfaceChanges = 0;
				for (int word = 0; word < surface.Length; word++)
				{
					uint before = previousSurface[word];
					uint after = surface[word];
					signChanges += math.countbits(signBits[word] ^ previous[word]);
					if (after != before)
					{
						// A thin panel can stay inside the deadband forever. Ignore adjacent
						// crossings so sensor noise moving a wall by one voxel stays filtered.
						uint added = after & ~before & ~Neighbors(previousSurface, word);
						uint lost = before & ~after & ~Neighbors(surface, word);
						surfaceChanges += math.countbits(added | lost);
					}
					if ((negative[word] | previous[word]) == 0) continue;
					uint behind = negative[word] & Neighbors(surface, word);
					uint exposed = ~negative[word] & Neighbors(previousSurface, word);
					signBits[word] = (signBits[word] | behind) & ~exposed;
				}
				changes.Value = math.max(signChanges, surfaceChanges);
			}

			private uint Neighbors(NativeArray<uint> bits, int word)
			{
				if (dim != VoxelsPerSignWord) return PackedNeighbors(bits, word);

				uint row = bits[word];
				uint adjacent = (row << 1) | (row >> 1);
				if (word % VoxelsPerSignWord != 0) adjacent |= bits[word - 1];
				if (word % VoxelsPerSignWord != VoxelsPerSignWord - 1) adjacent |= bits[word + 1];
				if (word >= VoxelsPerSignWord) adjacent |= bits[word - VoxelsPerSignWord];
				if (word + VoxelsPerSignWord < bits.Length) adjacent |= bits[word + VoxelsPerSignWord];
				return adjacent;
			}

			private uint PackedNeighbors(NativeArray<uint> bits, int word)
			{
				uint neighbors = 0;
				for (int bit = 0; bit < VoxelsPerSignWord; bit++)
				{
					int i = word * VoxelsPerSignWord + bit;
					int x = i % dim, y = i / dim % dim;
					int plane = dim * dim;
					if ((x > 0 && IsSet(bits, i - 1)) || (x + 1 < dim && IsSet(bits, i + 1)) ||
					    (y > 0 && IsSet(bits, i - dim)) || (y + 1 < dim && IsSet(bits, i + dim)) ||
					    (i >= plane && IsSet(bits, i - plane)) || (i + plane < voxels.Length && IsSet(bits, i + plane)))
						neighbors |= 1u << bit;
				}
				return neighbors;
			}

			private static bool IsSet(NativeArray<uint> bits, int i) =>
				(bits[i / VoxelsPerSignWord] & (1u << (i % VoxelsPerSignWord))) != 0;
		}

		private struct BakeColliderJob : IJob
		{
			public EntityId mesh;
			public MeshColliderCookingOptions options;

			public void Execute()
			{
				using AndroidTrace trace = new("EnvMesher.BakeCollider");
				Physics.BakeMesh(mesh, false, options);
			}
		}

		// jobs are left to finish whatever happens: they read buffers the worker disposes
		private static async Awaitable Finish(JobHandle handle)
		{
			JobHandle.ScheduleBatchedJobs();
			// ReSharper disable once MethodSupportsCancellation
			while (!handle.IsCompleted) await Awaitable.NextFrameAsync();
			handle.Complete();
		}

		/// <summary>
		/// Readback → surface nets → decimation → collider cook, each stage a chain of jobs
		/// awaited by polling, so the main thread only schedules, applies the decimated
		/// mesh and swaps it in
		/// </summary>
		private async Task RunMesherWorker(SemaphoreSlim available, CancellationToken ctkn)
		{
			EnvScanner scanner = EnvScanner.Instance;

			int vpcd = scanner.VoxPerChunkDim;
			int3 chunkSize = new(vpcd, vpcd, vpcd);

			NetMesher mesher = new();

			sbyte signBitDeadband = (sbyte)math.clamp(
				voxelSignDeadbandMeters / scanner.DistanceTruncationBand * sbyte.MaxValue, 1, sbyte.MaxValue - 1);

			EnvScanner.ChunkReadbackBuffer readbackBuffer = scanner.CreateChunkReadbackBuffer();
			VoxelSignBitsJob signs = new(vpcd, signBitDeadband);
			NativeArray<uint> empty = new(signs.signBits.Length, Allocator.Persistent);
			NativeArray<uint> portalMasks = new(ChunkPortals.MaxComponents * ChunkPortals.ComponentWords,
				Allocator.Persistent);
			NativeArray<int> portalComponents = new(1, Allocator.Persistent);

			// the chunk meshes have none, but the simplifier's API takes them
			NativeList<BlendShapeData> noBlendShapes = new(Allocator.Persistent);
			NativeList<BlendShapeData> simplifiedBlendShapes = new(Allocator.Persistent);

			Chunk activeChunk = null;
			uint activePendingChangeSum = 0;
			// completed before anything it reads is disposed
			JobHandle inFlight = default;
			Mesh.MeshDataArray surface = default, simplified = default;
			bool surfaceAllocated = false, simplifiedAllocated = false;

			try
			{
				while (!ctkn.IsCancellationRequested)
				{
					await available.WaitAsync(ctkn);
					ctkn.ThrowIfCancellationRequested();

					if (!TryTakeMostChanged(out activeChunk))
						continue;

					activePendingChangeSum = activeChunk.pendingMeshingChangeSum;

					// Clear() may have removed this queue entry while a worker was waking.
					if (!IsCurrentChunkWork(activeChunk, activePendingChangeSum))
					{
						activeChunk = null;
						continue;
					}

					bool readbackSuccess = await scanner.ReadbackChunkInto(activeChunk.chunkIndex, readbackBuffer, scanner.LiveVolume);

					if (!readbackSuccess)
					{
						AbortChunkWork(activeChunk, activePendingChangeSum);
						activeChunk = null;
						continue;
					}

					ctkn.ThrowIfCancellationRequested();

					uint meshedChangeSum = readbackBuffer.ChangeSum;

					int flippedVoxels = signs.Check(activeChunk, readbackBuffer.data, empty);
					if (flippedVoxels < meshFlippedVoxelsThreshold)
					{
						CommitChunkWork(activeChunk, activePendingChangeSum, meshedChangeSum);
						activeChunk = null;
						continue;
					}

					surface = Mesh.AllocateWritableMeshData(1);
					surfaceAllocated = true;
					JobHandle portalsJob = new ChunkPortals.ComponentsJob
					{
						solidBits = signs.signBits,
						masks = portalMasks,
						count = portalComponents
					}.Schedule();
					inFlight = JobHandle.CombineDependencies(
						mesher.Schedule(readbackBuffer.data, chunkSize, scanner.VoxSize, surface[0]), portalsJob);
					await Finish(inFlight);
					ctkn.ThrowIfCancellationRequested();

					Mesh target = activeChunk.backMesh;
					bool isPopulated = mesher.IndexCount > 0;

					if (isPopulated)
					{
						simplified = Mesh.AllocateWritableMeshData(1);
						simplifiedAllocated = true;
						simplifiedBlendShapes.Clear();

						using (new AndroidTrace.Latency("EnvMesher.Simplify latency"))
						{
							MeshSimplifier simplifier = new(Allocator.Persistent);
							JobHandle load = simplifier.ScheduleLoadMeshData(surface[0], decimationOptions);
							// Two long simplifications can occupy both Quest workers, including during a scan import.
							if (!lastSimplification.IsCompleted)
								load = JobHandle.CombineDependencies(load, lastSimplification);
							lastSimplification = simplifier.ScheduleSimplify(surface[0], noBlendShapes, decimationTarget, load);
							JobHandle write = simplifier.ScheduleWriteMeshData(surface[0], noBlendShapes, simplified[0],
								simplifiedBlendShapes, lastSimplification);
							inFlight = simplifier.Dispose(write);
							await Finish(inFlight);
						}
						ctkn.ThrowIfCancellationRequested();

						simplifiedAllocated = false;
						using (new AndroidTrace("EnvMesher.ApplyMesh"))
						{
							Mesh.ApplyAndDisposeWritableMeshData(simplified, target,
								MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds);
						}
						isPopulated = target.vertexCount > 0;
						// the submesh carries the surface's bounds, computed in its job; the
						// mesh's own bounds aren't derived from them
						if (isPopulated) target.bounds = target.GetSubMesh(0).bounds;
					}

					surfaceAllocated = false;
					surface.Dispose();

					if (isPopulated)
					{
						// cooked here rather than on the main thread when the collider takes it
						activeChunk.colliderBake = new BakeColliderJob
						{
							mesh = target.GetEntityId(),
							options = activeChunk.meshCollider.cookingOptions
						}.Schedule();
						inFlight = activeChunk.colliderBake;
						await Finish(inFlight);
						ctkn.ThrowIfCancellationRequested();
					}
					else target.Clear();

					using AndroidTrace trace = new("EnvMesher.PublishChunk");
					RememberMeshedSurface(activeChunk, signs.signBits, signs.surface, portalMasks, portalComponents[0]);

					if (CommitChunkWork(activeChunk, activePendingChangeSum, meshedChangeSum))
					{
						activeChunk.Present(isPopulated);
						ChunkMeshUpdated.Invoke(activeChunk);
					}

					activeChunk = null;
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception e)
			{
				Debug.LogException(e);
			}
			finally
			{
				inFlight.Complete();

				if (activeChunk != null)
					AbortChunkWork(activeChunk, activePendingChangeSum);

				if (surfaceAllocated) surface.Dispose();
				if (simplifiedAllocated) simplified.Dispose();
				mesher.Dispose();
				readbackBuffer.Dispose();
				empty.Dispose();
				signs.Dispose();
				portalMasks.Dispose();
				portalComponents.Dispose();
				noBlendShapes.Dispose();
				simplifiedBlendShapes.Dispose();
			}
		}
	}
}
