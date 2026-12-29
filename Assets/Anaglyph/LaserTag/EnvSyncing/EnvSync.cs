using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Anaglyph.LaserTag.Maps;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR.DepthKit.EnvScanning.Encoding;
using Anaglyph.XR.DepthKit.EnvScanning.Registration;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.LaserTag.EnvSyncing
{
	/// <summary>
	/// Shares the environment scan between headsets as small depth frames. Each headset
	/// integrates its own sensor at full resolution and broadcasts a downsampled frame
	/// of the same view when that scan changed its volume enough that peers need it;
	/// frames held back are folded into the next sent frame's weight. Late joiners pull
	/// the authority's chunks whole as a snapshot.
	/// </summary>
	public class EnvSync : MonoBehaviour, IEnvIntegrationGate
	{
		public static EnvSync Instance { get; private set; }

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => Instance = null;

		// frames are unreliable: a lost one only leaves peers a little less fused, while a
		// reliable one stalls all synced state behind its retransmission. Snapshot chunks
		// stay reliable, since a joiner has nothing else to fill a hole with
		private readonly SyncEventBytes frameEvent = new("env.frames", EventRoute.DirectUnreliable);
		private readonly SyncEventBytes chunkEvent = new("env.chunks", EventRoute.Direct);
		private readonly SyncEvent<SpaceFrame> restoreEvent = new("env.restored", EventRoute.Direct);
		private readonly SyncEvent<SnapshotRequest> snapshotRequest = new("env.snapshot", EventRoute.ToAuthority);
		private readonly SyncEvent<bool> visibleEvent = new("env.visible", EventRoute.Direct);

		// frames go unreliable, split by the bus into at most this; snapshot chunks are
		// reliable direct events, which the bus splits at any size
		private const int MaxFrameBytes = SyncBus.MaxUnreliableBytes;

		private const uint FramePayloadMagic = 0x324D5246; // "FRM2": shared-frame poses, no pose-graph node
		private const uint ChunkPayloadMagic = 0x4B4E4843; // "CHNK"

		// [magic][SpaceFrame][frame index] then the codec's bytes. The header's pose
		// is in the shared frame, as the sender's corrected alignment places it
		private const int ContextOffset = sizeof(uint);
		private const int ContextBytes = 32;
		private const int FrameIndexOffset = ContextOffset + ContextBytes;
		private const int FramePayloadHeaderBytes = FrameIndexOffset + sizeof(uint);

		// [magic][SpaceFrame][chunk index][request number] then the RLE bytes
		private const int ChunkIndexOffset = ContextOffset + ContextBytes;
		private const int RequestOffset = ChunkIndexOffset + sizeof(int);
		private const int ChunkPayloadHeaderBytes = RequestOffset + sizeof(uint);

		[Header("Frame sending")]
		// summed quantized voxel change a single frame must cause before it is worth
		// sending. below this the frame is integrated locally only
		[SerializeField] private uint frameChangeThreshold = 64;

		// change accumulated by frames NOT sent. once it crosses this, the next frame
		// goes out regardless, so a slowly changing scene cannot drift away unsent
		[SerializeField] private uint unsentChangeThreshold = 512;

		// floor between sends. each player sends in its own phase of this period so
		// two headsets dry-running the same wall rarely both send
		[SerializeField] private float minSecondsBetweenSends = 0.2f;

		// a frame goes out at least this often, changed or not. change is measured against this
		// headset's own volume, which peers may lack: frames lost on the wire, held while the
		// alignment was unconfirmed, or a peer whose scan was cleared
		[SerializeField] private float maxSecondsBetweenSends = 1f;

		[SerializeField] private DepthFrameCompression compression = DepthFrameCompression.PredictedDeflate;

		[Header("Frame receiving")]
		// peers' frames integrated per Unity frame, at most. frames arrive in bursts after a
		// network stall; each is a GPU decode/integrate chain and a mesher readback, so the
		// rest wait in arrival order for the next frames
		[SerializeField] private int framesIntegratedPerUpdate = 2;

		[Header("Snapshots")]
		// chunks encoded and sent per Unity frame while serving a joiner
		[SerializeField] private int snapshotChunksPerFrame = 2;

		private uint unsentChange;
		// local frames integrated since the last send, folded into the next sent frame's weight
		private int unsentFrames;
		private long lastSentSlot = long.MinValue;
		private double lastSentTime = double.NegativeInfinity;
		private uint sentFrameIndex;
		private readonly MemoryStream frameEncoding = new();
		private byte[] sendCodes = Array.Empty<byte>();
		private bool encodingFrame;
		private int sendGeneration;

		private NativeArray<byte> receivedCodes;
		private NativeArray<byte> chunkEncoding;
		private NativeArray<EnvScanner.Voxel> receivedVoxels;

		// Invalidates work that outlives a network session or a scan.
		private int syncGeneration;
		private SpaceFrame requestedScan;
		private uint requestNumber;
		private readonly HashSet<int> receivedIndices = new();

		// per-second traffic report for development builds: what went out, what came in,
		// and why anything was dropped. silent when nothing happened
		private int statSent, statSentBytes, statReceived, statReceivedBytes, statChunksSent, statChunksReceived, statHeld;
		private readonly Dictionary<string, int> statDrops = new();
		private float nextStatReport;

		// Two full bursts from a 20-player match. Older live frames lose value during a stall.
		private const int MaxPendingFrames = 40;
		private readonly Queue<ArraySegment<byte>> receivedFrames = new();
		private FrameDecode[] receiveBatch = Array.Empty<FrameDecode>();
		private bool decodingFrames;
		private int lastIntegrationFrame = -1;

		private readonly Queue<ArraySegment<byte>> receivedChunks = new();
		private const int SnapshotBatchSize = 2;
		private readonly ChunkDecode[] chunkBatch = new ChunkDecode[SnapshotBatchSize];
		private bool decodingChunk;
		private bool snapshotServing;
		private readonly Queue<ulong> snapshotQueue = new();
		private readonly Dictionary<ulong, uint> snapshotNumbers = new();
		private readonly Dictionary<ulong, List<int>> missingChunks = new();
		private readonly Dictionary<ulong, float> nextSnapshotAllowed = new();
		private const float SnapshotInterval = 4f;
		private float nextSnapshotTime;

		private bool CanShareScan => ColocationManager.Instance != null && SpaceManager.Instance != null;
		// scans are integrated and shared in the shown space's frame only
		private static bool CanIntegrate => SpaceManager.Instance != null && SpaceManager.Instance.Space != null && ColocationManager.HoldsSharedFrame;
		bool IEnvIntegrationGate.CanIntegrate => CanIntegrate;

		FrameCaptureMode IEnvIntegrationGate.GetFrameCaptureMode()
		{
			if (!CanSendFrame)
			{
				if (unsentFrames > 0) ResetPendingSend();
				return FrameCaptureMode.None;
			}
			return encodingFrame || CurrentSendSlot() == lastSentSlot ? FrameCaptureMode.ChangeOnly : FrameCaptureMode.Full;
		}

		private bool CanSendScan => CanShareScan && CanIntegrate;
		private bool CanSendFrame => SyncBus.MayHaveRemotePeers && CanSendScan &&
			ColocationManager.IsLocalized && !ColocationManager.AlignmentUnconfirmed;
		private static SpaceFrame CurrentFrame => SpaceManager.Instance != null ? SpaceManager.Instance.Frame : default;
		private static bool FrameMatches(SpaceFrame frame) => frame.IsSet && frame == CurrentFrame;

		private void Awake()
		{
			Instance = this;

			frameEvent.Register(); frameEvent.ReceivedBorrowed += OnFrameReceived;
			chunkEvent.Register(); chunkEvent.ReceivedBorrowed += OnChunkReceived;
			restoreEvent.Register(); restoreEvent.Received += HandleRestore;
			snapshotRequest.Register(); snapshotRequest.Received += OnSnapshotRequested;
			visibleEvent.Register(); visibleEvent.Received += OnVisibleReceived;

			SyncBus.Activated += OnBusActivated;
			SyncBus.Deactivated += OnBusDeactivated;
			NetcodeManagement.StateChanged += OnNetcodeStateChanged;
			ColocationManager.LocalizedChanged += OnLocalizedChanged;
		}

		private void Start()
		{
			SpaceManager.FrameChanged += OnWorldFrameRebased;

			if (EnvScanner.Instance != null)
			{
				EnvScanner.Instance.Cleared += OnScanCleared;
				EnvScanner.Instance.ScanRestored += OnScanRestored;
				EnvScanner.Instance.IntegrationGate = this;
			}

			SubscribeFrameSender();
		}

		private void OnEnable()
		{
			if (didStart) SubscribeFrameSender();
		}

		private void SubscribeFrameSender()
		{
			SyncBus.PeersChanged += HandlePeersChanged;
			HandlePeersChanged();
		}

		private void OnDisable()
		{
			ResetPendingSend();
			SyncBus.PeersChanged -= HandlePeersChanged;
			if (EnvScanner.Instance != null) EnvScanner.Instance.FrameCaptured -= OnFrameCaptured;
		}

		private void OnDestroy()
		{
			SpaceManager.FrameChanged -= OnWorldFrameRebased;

			if (EnvScanner.Instance != null)
			{
				EnvScanner.Instance.Cleared -= OnScanCleared;
				EnvScanner.Instance.ScanRestored -= OnScanRestored;
				EnvScanner.Instance.IntegrationGate = null;
			}

			syncGeneration++;
			ClearIncoming();

			if (receivedCodes.IsCreated) receivedCodes.Dispose();
			if (chunkEncoding.IsCreated) chunkEncoding.Dispose();
			if (receivedVoxels.IsCreated) receivedVoxels.Dispose();

			SyncBus.Activated -= OnBusActivated;
			SyncBus.Deactivated -= OnBusDeactivated;
			frameEvent.ReceivedBorrowed -= OnFrameReceived; frameEvent.Unregister();
			chunkEvent.ReceivedBorrowed -= OnChunkReceived; chunkEvent.Unregister();
			restoreEvent.Received -= HandleRestore; restoreEvent.Unregister();
			snapshotRequest.Received -= OnSnapshotRequested; snapshotRequest.Unregister();
			visibleEvent.Received -= OnVisibleReceived; visibleEvent.Unregister();
			NetcodeManagement.StateChanged -= OnNetcodeStateChanged;
			ColocationManager.LocalizedChanged -= OnLocalizedChanged;
		}

		private void ClearIncoming()
		{
			while (receivedFrames.TryDequeue(out ArraySegment<byte> frame))
				ArrayPool<byte>.Shared.Return(frame.Array);
			while (receivedChunks.TryDequeue(out ArraySegment<byte> chunk))
				ArrayPool<byte>.Shared.Return(chunk.Array);
		}

		private void ResetPendingSend()
		{
			sendGeneration++;
			unsentChange = 0;
			unsentFrames = 0;
		}

		private void HandlePeersChanged()
		{
			List<ulong> departed = null;
			foreach (ulong client in snapshotNumbers.Keys)
				if (!SyncBus.MayHavePeer(client)) (departed ??= new List<ulong>()).Add(client);
			if (departed != null)
			{
				foreach (ulong client in departed)
				{
					snapshotNumbers.Remove(client);
					missingChunks.Remove(client);
					nextSnapshotAllowed.Remove(client);
				}
			}

			ResetPendingSend();
			lastSentSlot = long.MinValue;
			lastSentTime = double.NegativeInfinity;
			EnvScanner scanner = EnvScanner.Instance;
			if (scanner == null) return;
			scanner.FrameCaptured -= OnFrameCaptured;
			if (SyncBus.MayHaveRemotePeers) scanner.FrameCaptured += OnFrameCaptured;
		}

		private void ResetSendState()
		{
			if (didStart && isActiveAndEnabled) HandlePeersChanged();
			requestedScan = default;
			ClearIncoming();
			receivedIndices.Clear();
			ForgetSnapshots();
		}

		/// <summary>A cleared scan is a new volume; nothing remembered about the old one applies.</summary>
		private void OnScanCleared()
		{
			syncGeneration++;
			ResetSendState();
		}

		/// <summary>
		/// The map changed under us, so world space now sits somewhere else and the scan
		/// describes the room in the wrong place. Every peer drops its own — including the
		/// frames it received, which were measured in that same outgoing frame.
		/// </summary>
		private void OnWorldFrameRebased()
		{
			syncGeneration++;
			ResetSendState();

			if (EnvScanner.Instance != null)
				EnvScanner.Instance.Clear();
		}

		private void OnLocalizedChanged(bool isLocalized)
		{
			if (!isLocalized) ResetPendingSend();
			HandleScannerActivity();
		}

		private void OnNetcodeStateChanged(NetcodeState state) => HandleScannerActivity();

		private void HandleScannerActivity()
		{
			if (EnvMesher.Instance) EnvMesher.Instance.enabled = CanIntegrate;
		}

		private void OnBusActivated()
		{
			syncGeneration++;
			ResetSendState();

			// Don't reset if authority, because the authority determines the coordinate system
			// so their scan will be aligned with the environment
			if (!SyncBus.IsAuthority && EnvScanner.Instance != null)
				EnvScanner.Instance.Clear();
		}

		private void OnBusDeactivated()
		{
			syncGeneration++;
			ResetSendState();
		}

		public void SetEnvMeshVisibleEveryone(bool visible)
		{
			visibleEvent.Raise(visible);
		}

		private void OnVisibleReceived(ulong sender, bool visible)
		{
			if (EnvMesher.Instance != null)
				EnvMesher.Instance.SetChunksVisible(visible);
		}

		private void Update()
		{
			HandleScannerActivity();

			SpaceFrame frame = CurrentFrame;
			if (SyncBus.Active && !SyncBus.IsAuthority && frame.IsSet && requestedScan != frame)
			{
				requestedScan = frame;
				receivedIndices.Clear();
				snapshotRequest.Raise(new SnapshotRequest { context = frame, number = ++requestNumber });
				Debug.Log($"[{nameof(EnvSync)}] requested a scan snapshot from the authority");
			}

			if (!decodingFrames && receivedFrames.Count > 0 && framesIntegratedPerUpdate > 0)
				DecodeFrames(syncGeneration).RunUntilCancelled();

			if (!decodingChunk && receivedChunks.Count > 0 && EnvScanner.Instance)
				ReceiveChunks(syncGeneration).RunUntilCancelled();

			if (!snapshotServing && snapshotQueue.Count > 0 && Time.unscaledTime >= nextSnapshotTime &&
			    EnvScanner.Instance && !EnvScanner.Instance.IsRestoring)
				ServeSnapshots(syncGeneration).RunUntilCancelled();

			ReportStats();
		}

		[System.Diagnostics.Conditional("UNITY_EDITOR"), System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
		private void Drop(string reason)
		{
			statDrops.TryGetValue(reason, out int n);
			statDrops[reason] = n + 1;
		}

		private void ReportStats()
		{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			if (Time.unscaledTime < nextStatReport) return;
			nextStatReport = Time.unscaledTime + 1f;

			// quiet off-network; in a session the line always prints so a stalled sync shows
			// its gating state instead of nothing
			if (!SyncBus.Active && statSent == 0 && statReceived == 0 && statChunksSent == 0 && statChunksReceived == 0 && statDrops.Count == 0) return;

			SpaceManager manager = SpaceManager.Instance;
			StringBuilder sb = new($"[{nameof(EnvSync)}] frames out {statSent} ({statSentBytes}B) in {statReceived} ({statReceivedBytes}B), held {statHeld}, chunks out {statChunksSent} in {statChunksReceived}");
			foreach (KeyValuePair<string, int> drop in statDrops) sb.Append($", dropped {drop.Value} ({drop.Key})");
			sb.Append($" | bus={SyncBus.Active} authority={SyncBus.IsAuthority} role={manager?.Role} localized={ColocationManager.IsLocalized} share={CanShareScan} send={CanSendScan} integrate={CanIntegrate} space={CurrentFrame.IsSet} snapshotRequested={requestedScan.IsSet} snapshotQueue={snapshotQueue.Count}");
			Debug.Log(sb.ToString());

			statSent = statSentBytes = statReceived = statReceivedBytes = statChunksSent = statChunksReceived = statHeld = 0;
			statDrops.Clear();
#endif
		}

		// ---- frames ------------------------------------------------------------

		/// <summary>
		/// The scanner integrated the local sensor frame and measured what it did to the
		/// volume. Send it if peers need it: a big change, or enough small ones held back
		/// </summary>
		private void OnFrameCaptured(EnvScanner.CapturedFrame captured)
		{
			if (!CanSendFrame)
			{
				ResetPendingSend();
				Drop("local frame: cannot send (not localized / not shareable / gate closed)");
				return;
			}

			unsentChange += captured.change;
			unsentFrames++;
			if (!captured.codes.IsCreated || encodingFrame || CurrentSendSlot() == lastSentSlot) return;

			bool refreshDue = Time.unscaledTimeAsDouble - lastSentTime >= maxSecondsBetweenSends;
			if (captured.change < frameChangeThreshold && unsentChange < unsentChangeThreshold && !refreshDue) { statHeld++; return; }

			using AndroidTrace trace = new("EnvSync.QueueFrame");
			DepthFrameHeader header = captured.header;
			header.weight = (ushort)Math.Clamp(unsentFrames, 1, MaxFrameWeight);

			// The scanner owns the readback only until this callback returns.
			if (sendCodes.Length != captured.codes.Length) sendCodes = new byte[captured.codes.Length];
			captured.codes.CopyTo(sendCodes);
			SendFrame(header, compression, CurrentFrame, sendGeneration).RunUntilCancelled();
		}

		private long CurrentSendSlot()
		{
			double period = Math.Max(minSecondsBetweenSends, 0.01f);
			double phase = SyncBus.LocalClientId % 8 / 8.0 * period;
			return (long)Math.Floor((Time.unscaledTimeAsDouble - phase) / period);
		}

		private async Awaitable SendFrame(DepthFrameHeader header, DepthFrameCompression format, SpaceFrame context, int generation)
		{
			CancellationToken cancellation = destroyCancellationToken;
			uint change = unsentChange;
			int frames = unsentFrames;
			encodingFrame = true;
			try
			{
				await Awaitable.BackgroundThreadAsync();
				try
				{
					using AndroidTrace encode = new("EnvSync.EncodeFrame");
					frameEncoding.SetLength(FramePayloadHeaderBytes);
					frameEncoding.Position = FramePayloadHeaderBytes;
					DepthFrameCodec.Encode(header, sendCodes.AsSpan(), format, frameEncoding);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}

				cancellation.ThrowIfCancellationRequested();
				if (generation != sendGeneration || !isActiveAndEnabled || !CanSendFrame || !FrameMatches(context)) return;

				using AndroidTrace trace = new("EnvSync.SendFrame");
				int payloadSize = (int)frameEncoding.Length;
				if (payloadSize > MaxFrameBytes)
				{
					Debug.LogWarning($"[{nameof(EnvSync)}] Frame payload ({payloadSize}B) exceeds the unreliable cap ({MaxFrameBytes}B)");
					return;
				}

				byte[] payload = frameEncoding.GetBuffer();
				SyncBytes.Write(payload, 0, FramePayloadMagic);
				WriteContext(payload, context);
				SyncBytes.Write(payload, FrameIndexOffset, ++sentFrameIndex);
				frameEvent.Raise(new ArraySegment<byte>(payload, 0, payloadSize));
				statSent++;
				statSentBytes += payloadSize;

				// Readbacks that arrived during compression still count towards the next send.
				if (generation != sendGeneration) return;
				unsentChange -= change;
				unsentFrames -= frames;
				lastSentSlot = CurrentSendSlot();
				lastSentTime = Time.unscaledTimeAsDouble;
			}
			finally
			{
				encodingFrame = false;
			}
		}

		// matches maxIntegCountSettle in EnvScanner.compute
		private const int MaxFrameWeight = 16;

		private void OnFrameReceived(ulong sender, ArraySegment<byte> payload)
		{
			// Direct events also invoke locally; the scanner integrated the full-res sensor
			// this frame was captured from
			if (sender == SyncBus.LocalClientId) return;

			if (payload.Count < FramePayloadHeaderBytes || payload.Count > MaxFrameBytes) { Drop("frame: bad size"); return; }
			if (SyncBytes.Read<uint>(payload, 0) != FramePayloadMagic) { Drop("frame: bad magic"); return; }

			if (receivedFrames.Count >= MaxPendingFrames)
			{
				using AndroidTrace trace = new("EnvSync.FrameBacklog");
				ArrayPool<byte>.Shared.Return(receivedFrames.Dequeue().Array);
				Drop("frame: receive backlog");
			}

			receivedFrames.Enqueue(KeepPayload(payload));
		}

		private static ArraySegment<byte> KeepPayload(ArraySegment<byte> payload)
		{
			byte[] kept = ArrayPool<byte>.Shared.Rent(payload.Count);
			Buffer.BlockCopy(payload.Array, payload.Offset, kept, 0, payload.Count);
			return new ArraySegment<byte>(kept, 0, payload.Count);
		}

		private struct FrameDecode
		{
			public ArraySegment<byte> payload;
			public DepthFrameHeader header;
			public byte[] codes;
			public bool decoded;

			public void Decode()
			{
				using AndroidTrace trace = new("EnvSync.DecodeFrame");
				if (codes == null || codes.Length < header.PackedBytes) codes = new byte[header.PackedBytes];
				decoded = DepthFrameCodec.Decode(payload, FramePayloadHeaderBytes, header, codes.AsSpan(0, header.PackedBytes));
			}
		}

		private int TakeFrameBatch()
		{
			int count = 0;
			int limit = Math.Min(framesIntegratedPerUpdate, receivedFrames.Count);
			if (receiveBatch.Length < limit) Array.Resize(ref receiveBatch, limit);
			bool ready = CanShareScan && EnvScanner.Instance && ColocationManager.HoldsSharedFrame;
			for (int i = 0; i < limit; i++)
			{
				ArraySegment<byte> payload = receivedFrames.Dequeue();
				if (!ready || !FrameMatches(ReadContext(payload)))
					Drop("frame: outside shared frame");
				else if (!DepthFrameCodec.TryReadHeader(payload, FramePayloadHeaderBytes, out receiveBatch[count].header))
					Drop("frame: bad header");
				else
				{
					receiveBatch[count++].payload = payload;
					continue;
				}

				ArrayPool<byte>.Shared.Return(payload.Array);
			}

			return count;
		}

		private async Awaitable DecodeBatch(int count)
		{
			await Awaitable.BackgroundThreadAsync();
			try
			{
				for (int i = 0; i < count; i++) receiveBatch[i].Decode();
			}
			finally
			{
				await Awaitable.MainThreadAsync();
			}
		}

		private async Awaitable DecodeFrames(int generation)
		{
			CancellationToken cancellation = destroyCancellationToken;
			decodingFrames = true;
			try
			{
				// Start the next batch as soon as this one lands, even when the worker returned after Update.
				while (receivedFrames.Count > 0 && generation == syncGeneration)
				{
					int count = TakeFrameBatch();
					if (count == 0) return;
					try
					{
						await DecodeBatch(count);
						cancellation.ThrowIfCancellationRequested();
						if (lastIntegrationFrame == Time.frameCount) await Awaitable.NextFrameAsync(cancellation);
						if (generation != syncGeneration || !isActiveAndEnabled || !CanShareScan || !EnvScanner.Instance || !ColocationManager.HoldsSharedFrame) return;
						lastIntegrationFrame = Time.frameCount;
						for (int i = 0; i < count; i++) IntegrateReceivedFrame(receiveBatch[i]);
					}
					finally
					{
						for (int i = 0; i < count; i++)
						{
							ArrayPool<byte>.Shared.Return(receiveBatch[i].payload.Array);
							receiveBatch[i].payload = default;
						}
					}
				}
			}
			finally
			{
				decodingFrames = false;
			}
		}

		private void IntegrateReceivedFrame(in FrameDecode frame)
		{
			using AndroidTrace trace = new("EnvSync.IntegrateFrame");
			if (!frame.decoded) { Drop("frame: decode failed"); return; }
			if (!FrameMatches(ReadContext(frame.payload))) { Drop("frame: context mismatch"); return; }
			int size = frame.header.PackedBytes;
			if (!receivedCodes.IsCreated || receivedCodes.Length != size)
			{
				if (receivedCodes.IsCreated) receivedCodes.Dispose();
				receivedCodes = new NativeArray<byte>(size, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
			}

			NativeArray<byte>.Copy(frame.codes, receivedCodes, size);
			if (EnvScanner.Instance.IntegrateFrame(frame.header, receivedCodes))
			{
				statReceived++;
				statReceivedBytes += frame.payload.Count;
			}
			else Drop("frame: scanner refused");
		}

		// ---- snapshots ---------------------------------------------------------

		private struct SnapshotRequest
		{
			public SpaceFrame context;
			public uint number;
		}

		// Restores can finish after a peer's first request. Each peer asks for a fresh
		// pass under its own number, including when it cleared the same space meanwhile.
		private void OnScanRestored()
		{
			if (!SyncBus.MayHaveRemotePeers || !SyncBus.IsAuthority || !CanShareScan || !CurrentFrame.IsSet) return;
			ForgetSnapshots();
			restoreEvent.Raise(CurrentFrame);
		}

		private void HandleRestore(ulong sender, SpaceFrame frame)
		{
			if (!SyncBus.Active || SyncBus.IsAuthority || sender != SyncBus.Current.OwnerClientId || !FrameMatches(frame)) return;
			requestedScan = default;
			while (receivedChunks.TryDequeue(out ArraySegment<byte> chunk))
				ArrayPool<byte>.Shared.Return(chunk.Array);
		}

		private void ForgetSnapshots()
		{
			chunkEvent.DiscardPending();
			snapshotQueue.Clear();
			snapshotNumbers.Clear();
			missingChunks.Clear();
			nextSnapshotAllowed.Clear();
			nextSnapshotTime = 0;
		}

		private void OnSnapshotRequested(ulong sender, SnapshotRequest request)
		{
			if (!SyncBus.MayHavePeer(sender)) return;
			if (!SyncBus.IsAuthority) { Drop("snapshot request: not authority"); return; }
			if (!CanShareScan) { Drop("snapshot request: not shareable"); return; }
			if (!FrameMatches(request.context)) { Drop("snapshot request: context mismatch"); return; }
			if (snapshotNumbers.TryGetValue(sender, out uint number) && number == request.number) return;

			chunkEvent.DiscardPending(sender);
			snapshotNumbers[sender] = request.number;
			missingChunks.Remove(sender);
			QueueSnapshot(sender);
		}

		private void QueueSnapshot(ulong client)
		{
			if (!snapshotQueue.Contains(client)) snapshotQueue.Enqueue(client);
			nextSnapshotTime = 0;
		}

		private List<int> CollectRecipients(List<(ulong client, uint number)> recipients)
		{
			recipients.Clear();
			List<int> retry = null;
			nextSnapshotTime = float.PositiveInfinity;
			float now = Time.unscaledTime;
			int waiting = snapshotQueue.Count;
			for (int i = 0; i < waiting; i++)
			{
				ulong client = snapshotQueue.Dequeue();
				if (!SyncBus.MayHavePeer(client) || !snapshotNumbers.TryGetValue(client, out uint number)) continue;
				if (nextSnapshotAllowed.TryGetValue(client, out float ready) && ready > now)
				{
					snapshotQueue.Enqueue(client);
					nextSnapshotTime = Mathf.Min(nextSnapshotTime, ready);
					continue;
				}
				// Retries share only the failed subset of their original pass.
				missingChunks.TryGetValue(client, out List<int> subset);
				if (recipients.Count > 0 && retry != subset)
				{
					snapshotQueue.Enqueue(client);
					nextSnapshotTime = 0;
					continue;
				}
				retry = subset;
				missingChunks.Remove(client);
				nextSnapshotAllowed[client] = now + SnapshotInterval;
				recipients.Add((client, number));
			}
			return retry;
		}

		private void PruneRecipients(List<(ulong client, uint number)> recipients)
		{
			for (int i = recipients.Count - 1; i >= 0; i--)
			{
				(ulong client, uint number) = recipients[i];
				if (!snapshotNumbers.TryGetValue(client, out uint current) || current != number ||
				    !SyncBus.MayHavePeer(client))
					recipients.RemoveAt(i);
			}
		}

		private static int MaxEncodedBytes(int voxels) => voxels * EnvScanner.Voxel.stride + voxels / 64 + 64;

		private bool CanServe(int generation, SpaceFrame context) =>
			this && generation == syncGeneration && SyncBus.IsAuthority && SyncBus.MayHaveRemotePeers && FrameMatches(context);

		/// <summary>One of two reusable slots. Each GPU read finishes before its bytes are encoded or reused.</summary>
		private sealed class SnapshotChunk : IDisposable
		{
			public readonly EnvScanner.ChunkReadbackBuffer readback;
			public readonly NativeList<byte> encoding;
			public readonly MemoryStream output = new();
			public Awaitable<bool> read;
			public int index;
			public bool loaded;

			public SnapshotChunk(EnvScanner scanner)
			{
				readback = scanner.CreateChunkReadbackBuffer();
				encoding = new NativeList<byte>(MaxEncodedBytes(readback.data.Length), Allocator.Persistent);
			}

			public void Dispose()
			{
				readback.Dispose();
				encoding.Dispose();
				output.Dispose();
			}
		}

		private static async Awaitable CompressChunks(SnapshotChunk[] batch, int count)
		{
			await Awaitable.BackgroundThreadAsync();
			try
			{
				using AndroidTrace trace = new("EnvSync.CompressChunk");
				for (int i = 0; i < count; i++)
				{
					SnapshotChunk chunk = batch[i];
					if (!chunk.loaded || !VolumeRLE.HasObservations(chunk.readback.data.Length, chunk.encoding.Length)) continue;
					chunk.output.SetLength(ChunkPayloadHeaderBytes);
					chunk.output.Position = ChunkPayloadHeaderBytes;
					DepthFrameCodec.Deflate(chunk.encoding.AsArray(), chunk.output);
				}
			}
			finally
			{
				await Awaitable.MainThreadAsync();
			}
		}

		private void SendChunk(SnapshotChunk chunk, SpaceFrame context, List<(ulong client, uint number)> recipients,
			ulong[] targets)
		{
			using AndroidTrace send = new("EnvSync.SendChunk");
			byte[] payload = chunk.output.GetBuffer();
			SyncBytes.Write(payload, 0, ChunkPayloadMagic);
			WriteContext(payload, context);
			SyncBytes.Write(payload, ChunkIndexOffset, chunk.index);
			ArraySegment<byte> data = new(payload, 0, (int)chunk.output.Length);

			// Share the compressed bytes and the transport's pieces across matching requests.
			for (int start = 0; start < recipients.Count;)
			{
				uint number = recipients[start].number;
				int count = 0;
				while (start < recipients.Count && recipients[start].number == number)
					targets[count++] = recipients[start++].client;
				SyncBytes.Write(payload, RequestOffset, number);
				chunkEvent.RaiseToPeers(targets.AsSpan(0, count), data);
				statChunksSent += count;
			}
		}

		private async Awaitable ServeSnapshots(int generation)
		{
			EnvScanner scanner = EnvScanner.Instance;
			if (scanner == null || !SyncBus.IsAuthority || !SyncBus.MayHaveRemotePeers)
			{
				snapshotQueue.Clear();
				return;
			}

			CancellationToken cancellation = destroyCancellationToken;
			int limit = math.clamp(snapshotChunksPerFrame, 1, SnapshotBatchSize);
			SnapshotChunk[] batch = new SnapshotChunk[limit];
			List<(ulong client, uint number)> recipients = new();
			snapshotServing = true;
			try
			{
				while (generation == syncGeneration && snapshotQueue.Count > 0 && Time.unscaledTime >= nextSnapshotTime)
				{
					SpaceFrame context = CurrentFrame;
					if (!scanner || scanner.IsRestoring) return;
					List<int> indices = CollectRecipients(recipients);
					if (recipients.Count == 0 || !CanServe(generation, context)) continue;
					if (scanner.ChunkTable == null) continue;
					indices ??= await scanner.ReadbackStoredChunks();
					if (!scanner || !CanServe(generation, context)) return;
					PruneRecipients(recipients);
					if (indices == null)
					{
						foreach ((ulong client, uint _) in recipients) QueueSnapshot(client);
						continue;
					}

					recipients.Sort((a, b) => a.number.CompareTo(b.number));
					ulong[] targets = new ulong[recipients.Count];
					List<int> failed = null;
					for (int start = 0; start < indices.Count; start += limit)
					{
						while (scanner && scanner.IsRestoring && CanServe(generation, context))
							await Awaitable.NextFrameAsync(cancellation);
						if (!scanner || !CanServe(generation, context)) return;
						PruneRecipients(recipients);
						if (recipients.Count == 0) break;
						int count = math.min(limit, indices.Count - start);
						for (int i = 0; i < count; i++)
						{
							SnapshotChunk chunk = batch[i] ??= new SnapshotChunk(scanner);
							chunk.index = indices[start + i];
							chunk.output.SetLength(0);
							chunk.read = scanner.ReadbackChunkInto(chunk.index, chunk.readback);
						}

						for (int i = 0; i < count; i++)
						{
							SnapshotChunk chunk = batch[i];
							chunk.loaded = await chunk.read;
							if (!chunk.loaded) (failed ??= new List<int>()).Add(chunk.index);
						}
						if (!scanner || !CanServe(generation, context)) return;
						PruneRecipients(recipients);
						if (recipients.Count == 0) break;

						using (new AndroidTrace("EnvSync.PackChunk"))
						{
							for (int i = 0; i < count; i++)
							{
								SnapshotChunk chunk = batch[i];
								if (chunk.loaded) VolumeRLE.EncodeChunkNow(chunk.readback.data, chunk.encoding);
							}
						}
						await CompressChunks(batch, count);
						cancellation.ThrowIfCancellationRequested();
						if (!scanner || !CanServe(generation, context)) return;
						PruneRecipients(recipients);
						if (recipients.Count == 0) break;

						for (int i = 0; i < count; i++)
							if (batch[i].output.Length > ChunkPayloadHeaderBytes)
								SendChunk(batch[i], context, recipients, targets);
					}

					if (failed != null && recipients.Count != 0)
					{
						Drop("snapshot: chunk readback failed, retrying");
						foreach ((ulong client, uint _) in recipients)
						{
							missingChunks[client] = failed;
							QueueSnapshot(client);
						}
					}
				}
			}
			finally
			{
				foreach (SnapshotChunk chunk in batch) chunk?.Dispose();
				snapshotServing = false;
			}
		}

		private void OnChunkReceived(ulong sender, ArraySegment<byte> payload)
		{
			if (!SyncBus.Active || SyncBus.IsAuthority || sender != SyncBus.Current.OwnerClientId) return;
			if (!CanShareScan || !EnvScanner.Instance) { Drop("chunk: not shareable"); return; }
			if (payload.Count < ChunkPayloadHeaderBytes) { Drop("chunk: bad size"); return; }
			if (SyncBytes.Read<uint>(payload, 0) != ChunkPayloadMagic) { Drop("chunk: bad magic"); return; }
			if (!CurrentSnapshot(payload)) { Drop("chunk: superseded"); return; }
			int chunkIndex = SyncBytes.Read<int>(payload, ChunkIndexOffset);
			if (chunkIndex < 0 || chunkIndex >= EnvScanner.Instance.ChunkTableLength) { Drop("chunk: bad index"); return; }

			if (receivedIndices.Add(chunkIndex))
				receivedChunks.Enqueue(KeepPayload(payload));
		}

		private bool CurrentSnapshot(ArraySegment<byte> payload) =>
			requestedScan.IsSet && FrameMatches(requestedScan) && ReadContext(payload) == requestedScan &&
			SyncBytes.Read<uint>(payload, RequestOffset) == requestNumber;

		private struct ChunkDecode
		{
			public ArraySegment<byte> payload;
			public byte[] inflated;
			public int length;
			public bool valid;

			public void Inflate(int capacity)
			{
				if (inflated == null || inflated.Length != capacity) inflated = new byte[capacity];
				valid = DepthFrameCodec.TryInflate(payload, ChunkPayloadHeaderBytes, inflated, capacity, out length);
			}
		}

		private async Awaitable ReceiveChunks(int generation)
		{
			CancellationToken cancellation = destroyCancellationToken;
			EnvScanner scanner = EnvScanner.Instance;
			int side = scanner.VoxPerChunkDim;
			int voxels = side * side * side;
			int capacity = MaxEncodedBytes(voxels);
			int count = math.min(receivedChunks.Count, chunkBatch.Length);
			for (int i = 0; i < count; i++)
				chunkBatch[i].payload = receivedChunks.Dequeue();

			decodingChunk = true;
			try
			{
				await Awaitable.BackgroundThreadAsync();
				try
				{
					using AndroidTrace trace = new("EnvSync.InflateChunk");
					for (int i = 0; i < count; i++) chunkBatch[i].Inflate(capacity);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}

				cancellation.ThrowIfCancellationRequested();
				if (generation != syncGeneration || !scanner || !CanShareScan) return;
				using AndroidTrace upload = new("EnvSync.ReceiveChunk");

				if (!receivedVoxels.IsCreated || receivedVoxels.Length != voxels)
				{
					if (receivedVoxels.IsCreated) receivedVoxels.Dispose();
					if (chunkEncoding.IsCreated) chunkEncoding.Dispose();
					receivedVoxels = new NativeArray<EnvScanner.Voxel>(voxels, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
					chunkEncoding = new NativeArray<byte>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				}

				for (int i = 0; i < count; i++)
				{
					ChunkDecode chunk = chunkBatch[i];
					if (!CurrentSnapshot(chunk.payload)) continue;
					if (!chunk.valid) { Drop("chunk: inflate failed"); continue; }
					NativeArray<byte>.Copy(chunk.inflated, chunkEncoding, chunk.length);
					if (!VolumeRLE.DecodeChunkNow(chunkEncoding.GetSubArray(0, chunk.length), receivedVoxels))
					{
						Drop("chunk: decode failed");
						continue;
					}

					int index = SyncBytes.Read<int>(chunk.payload, ChunkIndexOffset);
					// Upload copies the voxels before awaiting the GPU acknowledgement.
					ConfirmUpload(scanner.UploadChunkAsync(index, receivedVoxels), generation).RunUntilCancelled();
				}
			}
			finally
			{
				for (int i = 0; i < count; i++)
				{
					ArrayPool<byte>.Shared.Return(chunkBatch[i].payload.Array);
					chunkBatch[i].payload = default;
				}
				decodingChunk = false;
			}
		}

		private async Awaitable ConfirmUpload(Awaitable<bool> upload, int generation)
		{
			bool accepted = await upload;
			if (!this || generation != syncGeneration) return;
			if (accepted) statChunksReceived++;
			else Drop("chunk: scanner refused");
		}

		// ---- payload helpers ---------------------------------------------------

		private static void WriteContext(byte[] payload, SpaceFrame context)
		{
			SyncBytes.Write(payload, ContextOffset, context.spaceId);
			SyncBytes.Write(payload, ContextOffset + 16, context.frameId);
		}

		private static SpaceFrame ReadContext(ArraySegment<byte> payload) =>
			new(SyncBytes.Read<Guid>(payload, ContextOffset), SyncBytes.Read<Guid>(payload, ContextOffset + 16));
	}
}
