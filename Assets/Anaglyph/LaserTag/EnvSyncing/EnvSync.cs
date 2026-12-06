using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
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

		// while a joiner is still registering, the authority's scan keeps growing; the
		// reference it registers against must grow with it, so the snapshot is refreshed

		private uint unsentChange;
		// local frames integrated since the last send, folded into the next sent frame's weight
		private int unsentFrames;
		private long lastSentSlot = long.MinValue;
		private double lastSentTime = double.NegativeInfinity;
		private uint sentFrameIndex;
		private readonly MemoryStream sendEncoding = new();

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

		private readonly Queue<ArraySegment<byte>> receivedFrames = new();

		private bool snapshotServing;
		private readonly Queue<(ulong client, SpaceFrame context)> snapshotQueue = new();
		private readonly Dictionary<ulong, float> lastSnapshotRequest = new();

		private bool CanShareScan => ColocationManager.Instance != null && SpaceManager.Instance != null;
		// scans are integrated and shared in the shown space's frame only
		private static bool CanIntegrate => SpaceManager.Instance != null && SpaceManager.Instance.Space != null && ColocationManager.HoldsSharedFrame;
		bool IEnvIntegrationGate.CanIntegrate => CanIntegrate;
		private bool CanSendScan => CanShareScan && CanIntegrate;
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
				EnvScanner.Instance.FrameCaptured += OnFrameCaptured;
				EnvScanner.Instance.ScanRestored += OnScanRestored;
				EnvScanner.Instance.IntegrationGate = this;
			}
		}

		private void OnDestroy()
		{
			SpaceManager.FrameChanged -= OnWorldFrameRebased;

			if (EnvScanner.Instance != null)
			{
				EnvScanner.Instance.Cleared -= OnScanCleared;
				EnvScanner.Instance.FrameCaptured -= OnFrameCaptured;
				EnvScanner.Instance.ScanRestored -= OnScanRestored;
				EnvScanner.Instance.IntegrationGate = null;
			}

			syncGeneration++;
			ClearReceivedFrames();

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

		private void ClearReceivedFrames()
		{
			while (receivedFrames.TryDequeue(out ArraySegment<byte> received))
				ArrayPool<byte>.Shared.Return(received.Array);
		}

		private void ResetSendState()
		{
			unsentChange = 0;
			unsentFrames = 0;
			lastSentSlot = long.MinValue;
			lastSentTime = double.NegativeInfinity;
			requestedScan = default;
			ClearReceivedFrames();
			snapshotQueue.Clear();
			lastSnapshotRequest.Clear();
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

		private void OnLocalizedChanged(bool isLocalized) => HandleScannerActivity();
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

			for (int i = 0; i < framesIntegratedPerUpdate && receivedFrames.TryDequeue(out ArraySegment<byte> received); i++)
			{
				IntegrateReceivedFrame(received);
				ArrayPool<byte>.Shared.Return(received.Array);
			}

			if (!snapshotServing && snapshotQueue.Count > 0)
				ServeSnapshots(syncGeneration).RunUntilCancelled();

			ReportStats();
		}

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
			if (!SyncBus.Active) { unsentChange = 0; unsentFrames = 0; return; }
			if (!CanSendScan || !ColocationManager.IsLocalized || ColocationManager.AlignmentUnconfirmed)
			{
				unsentChange = 0;
				unsentFrames = 0;
				Drop("local frame: cannot send (not localized / not shareable / gate closed)");
				return;
			}

			unsentChange += captured.change;
			unsentFrames++;

			// sends sit in per-player slots of the period, so headsets looking at the same
			// surface tend to take turns rather than both sending the first frame they see
			double period = Math.Max(minSecondsBetweenSends, 0.01f);
			double phase = SyncBus.LocalClientId % 8 / 8.0 * period;
			long slot = (long)Math.Floor((Time.unscaledTimeAsDouble - phase) / period);
			if (slot == lastSentSlot) return;

			bool refreshDue = Time.unscaledTimeAsDouble - lastSentTime >= maxSecondsBetweenSends;
			if (captured.change < frameChangeThreshold && unsentChange < unsentChangeThreshold && !refreshDue) { statHeld++; return; }

			// peers integrate this frame once, with the weight of every local frame it stands
			// for, so their voxels move and settle as far as ours did. capped at the settle
			// count, beyond which extra weight changes nothing
			DepthFrameHeader header = captured.header;
			header.weight = (ushort)Math.Clamp(unsentFrames, 1, MaxFrameWeight);

			// encoded behind room for the payload header, into the stream kept for sends
			sendEncoding.SetLength(FramePayloadHeaderBytes);
			sendEncoding.Position = FramePayloadHeaderBytes;
			DepthFrameCodec.Encode(header, captured.codes, compression, sendEncoding);
			int payloadSize = (int)sendEncoding.Length;

			if (payloadSize > MaxFrameBytes)
			{
				Debug.LogWarning($"[{nameof(EnvSync)}] Frame payload ({payloadSize}B) exceeds the unreliable cap ({MaxFrameBytes}B)");
				return;
			}

			byte[] payload = sendEncoding.GetBuffer();
			SyncBytes.Write(payload, 0, FramePayloadMagic);
			WriteContext(payload, CurrentFrame);
			SyncBytes.Write(payload, FrameIndexOffset, ++sentFrameIndex);

			frameEvent.Raise(new ArraySegment<byte>(payload, 0, payloadSize));
			statSent++; statSentBytes += payloadSize;

			lastSentSlot = slot;
			lastSentTime = Time.unscaledTimeAsDouble;
			unsentChange = 0;
			unsentFrames = 0;
		}

		// matches maxIntegCountSettle in EnvScanner.compute
		private const int MaxFrameWeight = 16;

		private void OnFrameReceived(ulong sender, ArraySegment<byte> payload)
		{
			// Direct events also invoke locally; the scanner integrated the full-res sensor
			// this frame was captured from
			if (sender == SyncBus.LocalClientId) return;

			// the payload is valid only now, and the frame waits for Update
			byte[] kept = ArrayPool<byte>.Shared.Rent(payload.Count);
			Buffer.BlockCopy(payload.Array, payload.Offset, kept, 0, payload.Count);
			receivedFrames.Enqueue(new ArraySegment<byte>(kept, 0, payload.Count));
		}

		// checked when integrated, not when received: the context may change while it waits
		private void IntegrateReceivedFrame(ArraySegment<byte> payload)
		{
			if (!CanShareScan) { Drop("frame: colocation method not shareable"); return; }
			if (!EnvScanner.Instance) { Drop("frame: no scanner"); return; }
			// a peer's frame is in the shared frame; until this headset is in it too, the
			// frame would land in the wrong place
			if (!ColocationManager.HoldsSharedFrame) { Drop("frame: not in the shared frame yet"); return; }

			if (payload.Count < FramePayloadHeaderBytes || payload.Count > MaxFrameBytes) { Drop("frame: bad size"); return; }
			if (SyncBytes.Read<uint>(payload, 0) != FramePayloadMagic) { Drop("frame: bad magic"); return; }
			if (!FrameMatches(ReadContext(payload))) { Drop("frame: space/frame/scan context mismatch"); return; }

			if (!DepthFrameCodec.TryReadHeader(payload, FramePayloadHeaderBytes, out DepthFrameHeader header)) { Drop("frame: bad header"); return; }

			if (!receivedCodes.IsCreated || receivedCodes.Length != header.PackedBytes)
			{
				if (receivedCodes.IsCreated) receivedCodes.Dispose();
				receivedCodes = new NativeArray<byte>(header.PackedBytes, Allocator.Persistent);
			}

			if (!DepthFrameCodec.Decode(payload, FramePayloadHeaderBytes, header, receivedCodes))
			{
				Drop("frame: decode failed");
				return;
			}

			if (EnvScanner.Instance.IntegrateFrame(header, receivedCodes))
			{
				statReceived++;
				statReceivedBytes += payload.Count;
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
			if (!SyncBus.Active || !SyncBus.IsAuthority || !CanShareScan || !CurrentFrame.IsSet) return;
			snapshotQueue.Enqueue((EveryPeer, CurrentFrame));
		}

		private void OnSnapshotRequested(ulong sender, SpaceFrame context)
		{
			if (sender == SyncBus.LocalClientId) return;
			if (!SyncBus.IsAuthority) { Drop("snapshot request: not authority"); return; }
			if (!CanShareScan) { Drop("snapshot request: not shareable"); return; }
			if (!FrameMatches(context)) { Drop("snapshot request: context mismatch"); return; }
			if (lastSnapshotRequest.TryGetValue(sender, out float time) && Time.unscaledTime - time < 4) return;
			lastSnapshotRequest[sender] = Time.unscaledTime;

			Debug.Log($"[{nameof(EnvSync)}] serving a scan snapshot to client {sender}");
			snapshotQueue.Enqueue((sender, context));
		}

		/// <summary>
		/// Reads back every chunk this headset holds and sends each to the requester,
		/// a few per Unity frame so the GPU and the wire are never saturated
		/// </summary>
		private async Awaitable ServeSnapshots(int generation)
		{
			EnvScanner scanner = EnvScanner.Instance;
			if (scanner == null)
			{
				snapshotQueue.Clear();
				return;
			}

			snapshotServing = true;
			EnvScanner.ChunkReadbackBuffer readback = scanner.CreateChunkReadbackBuffer();
			NativeList<byte> encoding = new(Allocator.Persistent);

			try
			{
				while (generation == syncGeneration && SyncBus.Active && snapshotQueue.TryDequeue(out (ulong client, SpaceFrame context) request))
				{
					List<int> chunkIndices = await scanner.ReadbackStoredChunks();
					if (!this || generation != syncGeneration) return;
					if (chunkIndices == null) continue;

					int sentThisFrame = 0;

					foreach (int chunkIndex in chunkIndices)
					{
						if (generation != syncGeneration || !SyncBus.Active || !FrameMatches(request.context)) break;

						bool ok = await scanner.ReadbackChunkInto(chunkIndex, readback);
						if (!this || generation != syncGeneration) return;
						if (!ok) continue;

						VolumeRLE.EncodeChunkNow(readback.data, encoding);

						// a fully observed chunk's run-length data is ~64KB of near-identical
						// pairs; deflated it is a few KB. Any size goes: the bus splits and paces it
						sendEncoding.SetLength(ChunkPayloadHeaderBytes);
						sendEncoding.Position = ChunkPayloadHeaderBytes;
						DepthFrameCodec.Deflate(encoding.AsArray(), sendEncoding);

						byte[] payload = sendEncoding.GetBuffer();
						SyncBytes.Write(payload, 0, ChunkPayloadMagic);
						WriteContext(payload, request.context);
						SyncBytes.Write(payload, ChunkIndexOffset, chunkIndex);

						ArraySegment<byte> chunk = new(payload, 0, (int)sendEncoding.Length);
						if (request.client == EveryPeer) chunkEvent.Raise(chunk);
						else chunkEvent.RaiseTo(request.client, chunk);
						statChunksSent++;

						if (++sentThisFrame >= snapshotChunksPerFrame)
						{
							sentThisFrame = 0;
							await Awaitable.NextFrameAsync();
						}
					}
				}
			}
			catch (Exception e)
			{
				Debug.LogException(e, this);
			}
			finally
			{
				readback.Dispose();
				encoding.Dispose();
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

			EnvScanner scanner = EnvScanner.Instance;
			int voxelCount = scanner.VoxPerChunkDim * scanner.VoxPerChunkDim * scanner.VoxPerChunkDim;
			if (!receivedVoxels.IsCreated || receivedVoxels.Length != voxelCount)
			{
				if (receivedVoxels.IsCreated) receivedVoxels.Dispose();
				receivedVoxels = new NativeArray<EnvScanner.Voxel>(voxelCount, Allocator.Persistent);
			}

			// worst case RLE: every voxel raw, plus a control byte per run
			int maxRle = voxelCount * EnvScanner.Voxel.stride + voxelCount / 64 + 64;
			if (!chunkEncoding.IsCreated || chunkEncoding.Length != maxRle)
			{
				if (chunkEncoding.IsCreated) chunkEncoding.Dispose();
				chunkEncoding = new NativeArray<byte>(maxRle, Allocator.Persistent);
			}

			if (!DepthFrameCodec.TryInflate(payload, ChunkPayloadHeaderBytes, chunkEncoding, out int encodedLength)) { Drop("chunk: inflate failed"); return; }

			if (!VolumeRLE.DecodeChunkNow(chunkEncoding.GetSubArray(0, encodedLength), receivedVoxels)) { Drop("chunk: decode failed"); return; }

			if (scanner.UploadChunk(chunkIndex, receivedVoxels)) statChunksReceived++;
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
