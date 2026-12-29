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
		private readonly SyncEvent<SpaceFrame> snapshotRequest = new("env.snapshot", EventRoute.ToAuthority);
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

		// [magic][SpaceFrame][chunk index] then the RLE bytes
		private const int ChunkIndexOffset = ContextOffset + ContextBytes;
		private const int ChunkPayloadHeaderBytes = ChunkIndexOffset + sizeof(int);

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
		private byte[] inflatedChunk;
		private bool decodingChunk;
		private bool snapshotServing;
		private readonly Queue<(ulong client, SpaceFrame context)> snapshotQueue = new();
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
			snapshotQueue.Clear();
			nextSnapshotAllowed.Clear();
			nextSnapshotTime = 0;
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
				snapshotRequest.Raise(frame);
				Debug.Log($"[{nameof(EnvSync)}] requested a scan snapshot from the authority");
			}

			if (!decodingFrames && receivedFrames.Count > 0 && framesIntegratedPerUpdate > 0)
				DecodeFrames(syncGeneration).RunUntilCancelled();

			if (!decodingChunk && receivedChunks.TryDequeue(out ArraySegment<byte> chunk))
				ReceiveChunk(chunk, syncGeneration).RunUntilCancelled();

			if (!snapshotServing && snapshotQueue.Count > 0 && Time.unscaledTime >= nextSnapshotTime)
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

		// a snapshot request standing for every peer at once
		private const ulong EveryPeer = ulong.MaxValue;

		/// <summary>
		/// A saved scan was restored after peers may have taken their snapshot: they get the
		/// authority's whole scan again, which fuses over what they hold
		/// </summary>
		private void OnScanRestored()
		{
			if (!SyncBus.MayHaveRemotePeers || !SyncBus.IsAuthority || !CanShareScan || !CurrentFrame.IsSet) return;
			QueueSnapshot(EveryPeer, CurrentFrame);
		}

		private void OnSnapshotRequested(ulong sender, SpaceFrame context)
		{
			if (sender == SyncBus.LocalClientId) return;
			if (!SyncBus.IsAuthority) { Drop("snapshot request: not authority"); return; }
			if (!CanShareScan) { Drop("snapshot request: not shareable"); return; }
			if (!FrameMatches(context)) { Drop("snapshot request: context mismatch"); return; }
			QueueSnapshot(sender, context);
		}

		private bool SnapshotQueued(ulong client, SpaceFrame context) =>
			snapshotQueue.Contains((client, context)) || snapshotQueue.Contains((EveryPeer, context));

		private void QueueSnapshot(ulong client, SpaceFrame context)
		{
			if (SnapshotQueued(client, context)) return;
			if (client == EveryPeer) snapshotQueue.Clear();
			snapshotQueue.Enqueue((client, context));
			nextSnapshotTime = 0;
		}

		private void CollectRecipients(List<ulong> recipients, SpaceFrame context)
		{
			recipients.Clear();
			nextSnapshotTime = float.PositiveInfinity;
			float now = Time.unscaledTime;
			// A second request can mean that a peer cleared its scan during the first transfer.
			int waiting = snapshotQueue.Count;
			for (int i = 0; i < waiting; i++)
			{
				(ulong client, SpaceFrame frame) = snapshotQueue.Dequeue();
				if (frame != context || !HasRecipient(client)) continue;
				if (nextSnapshotAllowed.TryGetValue(client, out float ready) && ready > now)
				{
					snapshotQueue.Enqueue((client, frame));
					nextSnapshotTime = Mathf.Min(nextSnapshotTime, ready);
					continue;
				}
				nextSnapshotAllowed[client] = now + SnapshotInterval;
				recipients.Add(client);
			}
		}

		private static int MaxEncodedBytes(int voxels) => voxels * EnvScanner.Voxel.stride + voxels / 64 + 64;

		private bool CanServe(int generation, SpaceFrame context) =>
			this && generation == syncGeneration && SyncBus.IsAuthority && SyncBus.MayHaveRemotePeers && FrameMatches(context);

		private static bool HasRecipient(ulong client) => client == EveryPeer || SyncBus.MayHavePeer(client);

		/// <summary>Joiners waiting for the same scan share one readback and compression per chunk.</summary>
		private async Awaitable ServeSnapshots(int generation)
		{
			EnvScanner scanner = EnvScanner.Instance;
			if (scanner == null || !SyncBus.IsAuthority || !SyncBus.MayHaveRemotePeers)
			{
				snapshotQueue.Clear();
				return;
			}

			CancellationToken cancellation = destroyCancellationToken;
			using EnvScanner.ChunkReadbackBuffer readback = scanner.CreateChunkReadbackBuffer();
			using NativeList<byte> encoding = new(MaxEncodedBytes(readback.data.Length), Allocator.Persistent);
			using MemoryStream sendEncoding = new();
			List<ulong> recipients = new();
			snapshotServing = true;
			try
			{
				while (generation == syncGeneration && snapshotQueue.Count > 0 && Time.unscaledTime >= nextSnapshotTime)
				{
					SpaceFrame context = CurrentFrame;
					CollectRecipients(recipients, context);
					if (recipients.Count == 0 || !CanServe(generation, context)) continue;
					if (scanner.ChunkTable == null) continue;
					List<int> chunkIndices = await scanner.ReadbackStoredChunks();
					if (!CanServe(generation, context)) return;
					if (chunkIndices == null)
					{
						foreach (ulong client in recipients) QueueSnapshot(client, context);
						continue;
					}

					ulong[] targets = new ulong[recipients.Count];
					int sendFrame = -1;
					int sentThisFrame = 0;
					foreach (int chunkIndex in chunkIndices)
					{
						for (int i = recipients.Count - 1; i >= 0; i--)
							if (!HasRecipient(recipients[i]) || SnapshotQueued(recipients[i], context))
								recipients.RemoveAt(i);
						if (recipients.Count == 0) break;
						bool ok = await scanner.ReadbackChunkInto(chunkIndex, readback);
						for (int retry = 0; !ok && retry < 2 && CanServe(generation, context); retry++)
						{
							await Awaitable.NextFrameAsync(cancellation);
							if (!CanServe(generation, context)) return;
							ok = await scanner.ReadbackChunkInto(chunkIndex, readback);
						}
						if (!CanServe(generation, context)) return;
						if (!ok)
						{
							Drop("snapshot: chunk readback failed after retries");
							continue;
						}

						using (new AndroidTrace("EnvSync.PackChunk"))
							VolumeRLE.EncodeChunkNow(readback.data, encoding);

						NativeArray<byte> packed = encoding.AsArray();
						await Awaitable.BackgroundThreadAsync();
						try
						{
							using AndroidTrace trace = new("EnvSync.CompressChunk");
							sendEncoding.SetLength(ChunkPayloadHeaderBytes);
							sendEncoding.Position = ChunkPayloadHeaderBytes;
							DepthFrameCodec.Deflate(packed, sendEncoding);
						}
						finally
						{
							await Awaitable.MainThreadAsync();
						}

						if (!CanServe(generation, context)) return;
						byte[] payload = sendEncoding.GetBuffer();
						SyncBytes.Write(payload, 0, ChunkPayloadMagic);
						WriteContext(payload, context);
						SyncBytes.Write(payload, ChunkIndexOffset, chunkIndex);
						ArraySegment<byte> chunk = new(payload, 0, (int)sendEncoding.Length);
						if (sendFrame == Time.frameCount && sentThisFrame >= snapshotChunksPerFrame)
						{
							await Awaitable.NextFrameAsync(cancellation);
							if (!CanServe(generation, context)) return;
						}
						if (sendFrame != Time.frameCount)
						{
							sendFrame = Time.frameCount;
							sentThisFrame = 0;
						}

						using AndroidTrace send = new("EnvSync.SendChunk");
						if (recipients[0] == EveryPeer)
						{
							chunkEvent.Raise(chunk);
							statChunksSent++;
						}
						else
						{
							int count = 0;
							foreach (ulong client in recipients)
								if (HasRecipient(client)) targets[count++] = client;
							if (count == 0) break;
							chunkEvent.RaiseToPeers(targets.AsSpan(0, count), chunk);
							statChunksSent += count;
						}
						sentThisFrame++;
					}
				}
			}
			finally
			{
				snapshotServing = false;
			}
		}

		private void OnChunkReceived(ulong sender, ArraySegment<byte> payload)
		{
			if (sender == SyncBus.LocalClientId) return;
			if (!CanShareScan || !EnvScanner.Instance) { Drop("chunk: not shareable"); return; }
			if (payload.Count < ChunkPayloadHeaderBytes) { Drop("chunk: bad size"); return; }
			if (SyncBytes.Read<uint>(payload, 0) != ChunkPayloadMagic) { Drop("chunk: bad magic"); return; }
			if (!FrameMatches(ReadContext(payload))) { Drop("chunk: context mismatch"); return; }
			int chunkIndex = SyncBytes.Read<int>(payload, ChunkIndexOffset);
			if (chunkIndex < 0 || chunkIndex >= EnvScanner.Instance.ChunkTableLength) { Drop("chunk: bad index"); return; }

			receivedChunks.Enqueue(KeepPayload(payload));
		}

		private async Awaitable ReceiveChunk(ArraySegment<byte> payload, int generation)
		{
			CancellationToken cancellation = destroyCancellationToken;
			decodingChunk = true;
			try
			{
				EnvScanner scanner = EnvScanner.Instance;
				if (!scanner || !FrameMatches(ReadContext(payload))) return;
				int side = scanner.VoxPerChunkDim;
				int voxels = side * side * side;
				int capacity = MaxEncodedBytes(voxels);
				if (inflatedChunk == null || inflatedChunk.Length != capacity) inflatedChunk = new byte[capacity];

				int length;
				bool valid;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					using AndroidTrace trace = new("EnvSync.InflateChunk");
					valid = DepthFrameCodec.TryInflate(payload, ChunkPayloadHeaderBytes, inflatedChunk, capacity, out length);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}

				cancellation.ThrowIfCancellationRequested();
				if (generation != syncGeneration || !scanner || !CanShareScan || !FrameMatches(ReadContext(payload))) return;
				using AndroidTrace upload = new("EnvSync.ReceiveChunk");
				if (!valid) { Drop("chunk: inflate failed"); return; }

				if (!receivedVoxels.IsCreated || receivedVoxels.Length != voxels)
				{
					if (receivedVoxels.IsCreated) receivedVoxels.Dispose();
					if (chunkEncoding.IsCreated) chunkEncoding.Dispose();
					receivedVoxels = new NativeArray<EnvScanner.Voxel>(voxels, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
					chunkEncoding = new NativeArray<byte>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				}

				NativeArray<byte>.Copy(inflatedChunk, chunkEncoding, length);
				if (!VolumeRLE.DecodeChunkNow(chunkEncoding.GetSubArray(0, length), receivedVoxels)) { Drop("chunk: decode failed"); return; }

				int chunkIndex = SyncBytes.Read<int>(payload, ChunkIndexOffset);
				ConfirmUpload(scanner.UploadChunkAsync(chunkIndex, receivedVoxels), generation).RunUntilCancelled();
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(payload.Array);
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
