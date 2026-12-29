using System;
using System.Collections.Generic;
using System.Threading;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR.DepthKit.EnvScanning.Registration;
using Anaglyph.XR.VisualLocalization;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.SharedSpaces
{
	/// <summary>
	/// The views every headset has made, shared: a team on one side of a space may be all that
	/// ever sees it. A joiner asks the authority once and receives every shared view and landmark
	/// the authority holds (<see cref="VisualMapCodec"/>), and from then on every headset sends the
	/// views it adds that none of them has seen a place and heading from yet, and the new depths
	/// of its landmarks that have gone out and been refined since. Received views go
	/// into the map in their owner's raw tracking, under that owner's knot, so they move with the
	/// <see cref="KeyframeGraph"/>; this headset's tracking only localizes against them.
	/// A view is named by its owner and capture time on every headset, a landmark by its owner
	/// and the owner's id for it, and a knot by <see cref="KnotKeys"/>.
	///
	/// A view goes once it is <see cref="SettleSeconds"/> old and sights enough usable landmarks,
	/// the views after it having ranged them; one that still doesn't after
	/// <see cref="ViewWaitSeconds"/> is given up. The bus splits and paces the messages
	/// (<see cref="SyncBus.ReliableBytesPerSecond"/>), and keeps each sender's in order. A map
	/// the authority clears or replaces starts a new epoch, sent whole to everyone again.
	/// </summary>
	public sealed class VisualMapSync : IDisposable
	{
		/// <summary>Seconds a new view waits at least before it is sent: the views after it range its landmarks.</summary>
		public float SettleSeconds = 3f;
		/// <summary>Seconds a view goes on waiting for enough usable landmarks, or for someone to send it to.</summary>
		public float ViewWaitSeconds = 30f;
		/// <summary>A view sighting fewer usable landmarks than this can't be localized against, whatever else it covers: it isn't sent.</summary>
		public int MinLandmarks = 30;
		/// <summary>Seconds a joiner waits on the map it asked for before asking again: a few MB take a few seconds.</summary>
		public float RequestRetry = 30f;
		/// <summary>A view adds nothing while one already shared is this near, meters...</summary>
		public float CoverDistance = 1f;
		/// <summary>...and turned less than this, degrees: a headset new to a place has only these to match its views against, and matches few across more.</summary>
		public float CoverAngle = 20f;
		/// <summary>Seconds between messages of refined landmark depths.</summary>
		public float DepthSendSeconds = 2f;
		/// <summary>A landmark's depth goes out again once it has moved this share from what the others hold.</summary>
		public float DepthResendShare = 0.05f;

		private const uint Magic = 0x50534D57; // WMSP
		// [magic][epoch][kind][part][parts][owner][knots] then each knot, then the codec's bytes
		private const int HeaderBytes = sizeof(uint) + sizeof(ushort) + 1 + 2 * sizeof(ushort) + sizeof(uint) + sizeof(ushort);
		private const int KindOffset = sizeof(uint) + sizeof(ushort);
		private const int PartOffset = KindOffset + 1;
		private const int PartsOffset = PartOffset + sizeof(ushort);
		private const int OwnerOffset = PartsOffset + sizeof(ushort);
		private const int KnotsOffset = OwnerOffset + sizeof(uint);
		private const byte KindSnapshot = 0, KindViews = 1, KindGraph = 2, KindForget = 3, KindDepths = 4;
		// a landmark in a depths message: the owner's id for it, its inverse depth and sigma as halves
		private const int DepthEntryBytes = sizeof(int) + 2 * sizeof(ushort);
		private const byte RequestSnapshot = 0, RequestKeepAlive = 1, RequestForget = 2;
		// a joiner says it is still there this often, and is forgotten after this long without
		private const float KeepAliveSeconds = 10f, ForgetSeconds = 30f;
		private const int MaxEarlyMessages = 256;
		private const int ViewsPerMessage = 4;
		private const double SnapshotSelectionSeconds = 0.00045;
		private int session;

		private readonly SyncEventBytes requestEvent = new("vmap.request", EventRoute.ToAuthority);
		private readonly SyncEventBytes mapEvent = new("vmap.map", EventRoute.Direct);
		private readonly VisualLocalizer localizer;
		private readonly KeyframeGraph graph;
		private readonly TrackAnchoring track;
		private readonly string logTag;
		private readonly Action<string> outcome;
		private readonly Func<bool> holdViews;

		/// <param name="holdViews">Whether the views this headset adds should wait for now.</param>
		public VisualMapSync(VisualLocalizer localizer, KeyframeGraph graph, TrackAnchoring track, string logTag, Action<string> outcome, Func<bool> holdViews)
		{
			this.holdViews = holdViews;
			this.localizer = localizer;
			this.graph = graph;
			this.track = track;
			this.logTag = logTag;
			this.outcome = outcome;
			VisualMapCodec.Prepare();
			requestEvent.Register();
			requestEvent.Received += OnRequest;
			mapEvent.Register();
			mapEvent.Received += OnMap;
			localizer.KeyframeAdded += OnKeyframeAdded;
			localizer.Map.Cleared += OnMapCleared;
			localizer.Map.LandmarkDepthChanged += OnLandmarkDepthChanged;
			SyncBus.Deactivated += Reset;
			SyncBus.AuthorityChanged += OnAuthorityChanged;
		}

		public void Dispose()
		{
			session++;
			subscribers.Clear();
			arrived.Clear();
			requestEvent.Received -= OnRequest;
			requestEvent.Unregister();
			mapEvent.Received -= OnMap;
			mapEvent.Unregister();
			if (localizer)
			{
				localizer.KeyframeAdded -= OnKeyframeAdded;
				localizer.Map.Cleared -= OnMapCleared;
				localizer.Map.LandmarkDepthChanged -= OnLandmarkDepthChanged;
			}
			SyncBus.Deactivated -= Reset;
			SyncBus.AuthorityChanged -= OnAuthorityChanged;
		}

		private static bool IsJoiner => SyncBus.Active && !SyncBus.IsAuthority;
		private static bool IsHost => SyncBus.Active && SyncBus.IsAuthority;

		/// <summary>Call every frame. <paramref name="wanted"/>: whether this headset is aligning visually at all.</summary>
		public void Update(bool wanted)
		{
			using AndroidTrace trace = new("VisualMapSync.Update");
			if (IsHost) UpdateHost();
			else if (IsJoiner && wanted) UpdateJoiner();
			else return;

			// A depth update must enter the reliable queue after the view that introduces its landmark.
			if (buildingViews) return;
			SendRefinedDepths();
			SendSettledViews();
		}

		private void Reset()
		{
			// Alignment can outlive the connection. A partial snapshot cannot become the offline map.
			if (HasPartialHostMap && localizer) localizer.Map.Clear();
			session++;
			resync = false;
			subscribers.Clear();
			settling.Clear();
			HasHostMap = false;
			nextSnapshotPart = 0;
			arrived.Clear();
			early.Clear();
			earlyDepths.Clear();
			refined.Clear();
			idsByOwner.Clear();
			views.Clear();
			nextRequest = 0;
			asked = false;
			graph.ForgetSolvedAhead();
		}

		private void OnAuthorityChanged(bool _) => Reset();

		/// <summary>
		/// This joiner's alignment turned out wrong: asks the authority to take back everything
		/// shared under <paramref name="owner"/>, from every headset. Call before the map is cleared:
		/// what this headset asks for next comes after it, without those views to mislead it again.
		/// </summary>
		public void TakeBackShared(uint owner)
		{
			if (!IsJoiner) return;
			byte[] request = new byte[1 + sizeof(uint)];
			request[0] = RequestForget;
			SyncBytes.Write(request, 1, owner);
			requestEvent.Raise(request);
		}

		/// <summary>False for no headset or this one, whose views are never taken back.</summary>
		private bool Forget(uint owner)
		{
			if (owner == 0 || owner == graph.Owner) return false;
			int views = localizer.Map.RemoveOwner(owner);
			this.views.RemoveWhere(view => view.owner == owner);
			idsByOwner.Remove(owner);
			graph.Forget(owner);
			localizer.Map.RefreshPlacement();
			outcome($"MapSync: took back {views} views and the edges of a headset whose alignment was wrong");
			return true;
		}

		// ---- what everyone sends ---------------------------------------------------

		private readonly List<(VisualKeyframe keyframe, float addedAt)> settling = new();
		private const float SettledCheckInterval = 0.5f;
		private float nextSettledCheck;
		private bool buildingViews;

		private void OnKeyframeAdded(VisualKeyframe keyframe)
		{
			// an authority no one has asked yet sends it all when someone does: a view not usable by then still waits here
			if (IsHost || IsJoiner && HasHostMap) settling.Add((keyframe, Time.unscaledTime));
		}

		private ushort CurrentEpoch => IsHost ? epoch : hostEpoch;

		// a view any headset already holds this place and heading from adds nothing to send
		private bool AddsCoverage(VisualKeyframe view, HashSet<VisualKeyframe> selected = null)
		{
			float cosine = math.cos(math.radians(CoverAngle));
			Vector3 at = view.camera.position, forward = view.camera.forward;
			float radiusSquared = math.square(math.max(0, CoverDistance));
			foreach (VisualKeyframe k in localizer.Map.Keyframes)
				if ((k.shared || selected != null && selected.Contains(k)) && (k.camera.position - at).sqrMagnitude < radiusSquared && Vector3.Dot(k.camera.forward, forward) > cosine)
					return false;
			return true;
		}

		private bool SightsEnough(VisualKeyframe view)
		{
			int sighted = 0;
			foreach (int id in view.landmarks)
				if (id >= 0 && localizer.Map.TryGetLandmark(id, out Landmark l) && l.IsUsable && ++sighted >= MinLandmarks)
					return true;
			return false;
		}

		private void SendSettledViews()
		{
			if (settling.Count == 0 || holdViews() || Time.unscaledTime < nextSettledCheck) return;
			nextSettledCheck = Time.unscaledTime + SettledCheckInterval;
			bool anyoneToSendTo = !IsHost || subscribers.Count > 0;
			List<VisualKeyframe> settled = null;
			for (int i = 0; i < settling.Count; i++)
			{
				(VisualKeyframe view, float addedAt) = settling[i];
				float age = Time.unscaledTime - addedAt;
				if (age < SettleSeconds) continue;
				bool stillWanted = localizer.Map.Holds(view) && !view.shared;
				bool ready = stillWanted && anyoneToSendTo && SightsEnough(view);
				if (stillWanted && !ready && age < ViewWaitSeconds) continue;
				settling.RemoveAt(i--);
				if (!ready || !AddsCoverage(view)) continue;
				view.shared = true;
				(settled ??= new()).Add(view);
				if (settled.Count >= ViewsPerMessage) break;
			}

			if (settled != null) SendViews(settled).RunUntilCancelled();
		}

		private async Awaitable SendViews(List<VisualKeyframe> settled)
		{
			int sentSession = session;
			ushort sentEpoch = CurrentEpoch;
			buildingViews = true;
			try
			{
				byte[] message = await BuildAsync(KindViews, 0, 1, graph.Owner, settled);
				if (sentSession == session && sentEpoch == CurrentEpoch && SyncBus.Active) mapEvent.Raise(message);
			}
			finally
			{
				buildingViews = false;
			}
		}

		// the views' poses as their node has them, not as the graph does: the knots' place goes with them
		private async Awaitable<byte[]> BuildAsync(byte kind, int part, int parts, uint owner, List<VisualKeyframe> sending)
		{
			ushort sentEpoch = CurrentEpoch;
			VisualMapData data = VisualMapFile.Snapshot(localizer.Map, pose => pose, Quaternion.identity, sending, Raw, graph.WireNode);
			// this headset's own, which it names by its own ids: what the others hold of them from here on
			foreach (VisualMapData.Landmark l in data.landmarks)
			{
				if (l.owner != graph.Owner || !localizer.Map.TryGetLandmark(l.id, out Landmark own)) continue;
				// A targeted snapshot cannot advance what existing subscribers have received.
				if (kind == KindSnapshot && own.sentInverseDepth > 0) continue;
				NoteSent(own);
			}

			HashSet<ulong> named = new();
			List<PoseMessage> knots = new();
			void Name(ulong node)
			{
				if (node != 0 && named.Add(node))
					knots.Add(new PoseMessage { key = KnotKeys.Key(node), transform = graph.TransformOfWire(node) });
			}

			foreach (VisualMapData.Keyframe k in data.keyframes) Name(k.node);
			foreach (VisualMapData.Landmark l in data.landmarks) Name(l.node);

			await Awaitable.BackgroundThreadAsync();
			try
			{
				using AndroidTrace trace = new("VisualMapSync.Encode");
				byte[] bytes = VisualMapCodec.Encode(data);
				int knotSize = SyncBytes.Size<PoseMessage>();
				byte[] message = new byte[HeaderBytes + knots.Count * knotSize + bytes.Length];
				SyncBytes.Write(message, 0, Magic);
				SyncBytes.Write(message, sizeof(uint), sentEpoch);
				message[KindOffset] = kind;
				SyncBytes.Write(message, PartOffset, (ushort)part);
				SyncBytes.Write(message, PartsOffset, (ushort)parts);
				SyncBytes.Write(message, OwnerOffset, owner);
				SyncBytes.Write(message, KnotsOffset, (ushort)knots.Count);
				for (int i = 0; i < knots.Count; i++) SyncBytes.Write(message, HeaderBytes + i * knotSize, knots[i]);
				Buffer.BlockCopy(bytes, 0, message, HeaderBytes + knots.Count * knotSize, bytes.Length);
				return message;
			}
			finally
			{
				await Awaitable.MainThreadAsync();
			}
		}

		private Pose Raw(ulong node, Pose inNode) => track.Raw(node, inNode);

		// ---- refined depths --------------------------------------------------------

		// this headset's landmarks whose depth has moved since the last message
		private readonly HashSet<Landmark> refined = new();
		private float nextDepthSend;
		private int depthsSent, depthsReceived;
		private float nextDepthReport;

		// the depth a landmark is marked sent at: above 0, which reads as not sent yet
		private static void NoteSent(Landmark landmark)
		{
			landmark.sentInverseDepth = math.max(landmark.inverseDepth, 1e-6f);
			landmark.sentInverseDepthSigma = math.min(landmark.SharedInverseDepthSigma, 65000f);
			landmark.sentUnestablished = !landmark.established;
		}

		private void OnLandmarkDepthChanged(Landmark landmark)
		{
			if (SyncBus.Active && landmark.owner == graph.Owner && landmark.sentInverseDepth > 0) refined.Add(landmark);
		}

		private void SendRefinedDepths()
		{
			if (Time.unscaledTime >= nextDepthReport)
			{
				nextDepthReport = Time.unscaledTime + 60f;
				if (depthsSent + depthsReceived > 0) outcome($"MapSync: {depthsSent} refined depths sent, {depthsReceived} received");
			}

			if (refined.Count == 0 || Time.unscaledTime < nextDepthSend || holdViews()) return;
			nextDepthSend = Time.unscaledTime + DepthSendSeconds;

			List<Landmark> sending = new();
			foreach (Landmark l in refined)
			{
				if (l.references == 0) continue;
				float sigma = math.min(l.SharedInverseDepthSigma, 65000f);
				if (l.established && l.sentUnestablished ||
				    math.abs(l.inverseDepth - l.sentInverseDepth) >= DepthResendShare * l.sentInverseDepth ||
				    math.abs(sigma - l.sentInverseDepthSigma) >= DepthResendShare * math.max(l.sentInverseDepthSigma, 1e-6f))
					sending.Add(l);
			}
			refined.Clear();
			if (sending.Count == 0) return;

			byte[] message = new byte[HeaderBytes + sending.Count * DepthEntryBytes];
			SyncBytes.Write(message, 0, Magic);
			SyncBytes.Write(message, sizeof(uint), CurrentEpoch);
			message[KindOffset] = KindDepths;
			SyncBytes.Write(message, OwnerOffset, graph.Owner);
			for (int i = 0; i < sending.Count; i++)
			{
				Landmark l = sending[i];
				int at = HeaderBytes + i * DepthEntryBytes;
				SyncBytes.Write(message, at, l.ownerId);
				SyncBytes.Write(message, at + sizeof(int), ((half)l.inverseDepth).value);
				SyncBytes.Write(message, at + sizeof(int) + sizeof(ushort), ((half)math.min(l.SharedInverseDepthSigma, 65000f)).value);
				NoteSent(l);
			}

			depthsSent += sending.Count;
			mapEvent.Raise(message);
		}

		private void ApplyDepths(byte[] message, bool snapshotComplete = false)
		{
			using AndroidTrace trace = new("VisualMapSync.ApplyDepths");
			if (!localizer || !SyncBus.Active) return;
			// they may name landmarks of the map still on its way: applied after it
			if (IsJoiner && !HasHostMap && !snapshotComplete)
			{
				if (earlyDepths.Count < MaxEarlyMessages) earlyDepths.Add((early.Count, message));
				return;
			}

			if (SyncBytes.Read<ushort>(message, sizeof(uint)) != CurrentEpoch) return;
			uint owner = SyncBytes.Read<uint>(message, OwnerOffset);
			if (graph.IsForgotten(owner) || !idsByOwner.TryGetValue(owner, out Dictionary<int, int> ids)) return;
			for (int at = HeaderBytes; at + DepthEntryBytes <= message.Length; at += DepthEntryBytes)
			{
				if (!ids.TryGetValue(SyncBytes.Read<int>(message, at), out int id)) continue;
				float inverseDepth = new half { value = SyncBytes.Read<ushort>(message, at + sizeof(int)) };
				float inverseDepthSigma = new half { value = SyncBytes.Read<ushort>(message, at + sizeof(int) + sizeof(ushort)) };
				localizer.Map.SetDepth(id, inverseDepth, inverseDepthSigma);
				depthsReceived++;
			}
		}

		// ---- the authority ---------------------------------------------------------

		private sealed class Subscriber
		{
			public ulong client;
			public float heardAt;
			public bool needsSnapshot;
		}

		private readonly Dictionary<ulong, Subscriber> subscribers = new();
		private ushort epoch;

		/// <summary>The authority's map as it stands: bumped whenever it is cleared or replaced.</summary>
		public ushort Epoch => epoch;

		/// <summary>The joiners the authority shares its map with: those matching views by camera, heard from lately.</summary>
		public IEnumerable<ulong> Subscribers => subscribers.Keys;
		private bool resync;
		private bool buildingSnapshot;

		private void OnRequest(ulong sender, byte[] payload)
		{
			if (!IsHost || sender == SyncBus.LocalClientId) return;
			if (payload.Length == 1 + sizeof(uint) && payload[0] == RequestForget)
			{
				uint owner = SyncBytes.Read<uint>(payload, 1);
				if (!Forget(owner)) return;
				byte[] message = new byte[HeaderBytes];
				SyncBytes.Write(message, 0, Magic);
				SyncBytes.Write(message, sizeof(uint), epoch);
				message[KindOffset] = KindForget;
				SyncBytes.Write(message, OwnerOffset, owner);
				mapEvent.Raise(message);
				return;
			}

			bool known = subscribers.TryGetValue(sender, out Subscriber s);
			if (!known) subscribers[sender] = s = new Subscriber { client = sender };
			s.heardAt = Time.unscaledTime;
			if (payload.Length > 0 && payload[0] == RequestKeepAlive && known) return;
			s.needsSnapshot = true;
		}

		private void OnMapCleared()
		{
			HasPartialHostMap = applying;
			settling.Clear();
			refined.Clear();
			if (IsHost)
			{
				// A new frame is announced immediately, ahead of any queued snapshot of the old frame.
				mapEvent.DiscardPending();
				// restoring a saved map clears first and fills after: sent next frame, whole
				epoch++;
				views.Clear();
				idsByOwner.Clear();
				resync = true;
			}
			else if (!applying)
			{
				// a joiner's map is gone (searching again, its scan cleared): ask for the authority's anew
				session++;
				arrived.Clear();
				HasHostMap = false;
				nextSnapshotPart = 0;
				early.Clear();
				earlyDepths.Clear();
				idsByOwner.Clear();
				views.Clear();
				nextRequest = 0;
			}
		}

		private void UpdateHost()
		{
			List<ulong> gone = null;
			List<Subscriber> waiting = null;
			foreach ((ulong client, Subscriber s) in subscribers)
			{
				if (Time.unscaledTime - s.heardAt > ForgetSeconds)
				{
					(gone ??= new()).Add(client);
					continue;
				}

				s.needsSnapshot |= resync;
				if (!s.needsSnapshot || buildingSnapshot) continue;
				s.needsSnapshot = false;
				(waiting ??= new()).Add(s);
			}
			resync = false;
			if (gone != null) foreach (ulong client in gone) subscribers.Remove(client);
			if (waiting != null) SendSnapshot(waiting, epoch, session).RunUntilCancelled();
		}

		// Each part belongs to one owner. Landmark ids remain valid across parts from that owner.
		private async Awaitable SendSnapshot(List<Subscriber> recipients, ushort sentEpoch, int sentSession)
		{
			CancellationToken cancellation = localizer.destroyCancellationToken;
			bool Current() => sentSession == session && sentEpoch == epoch && IsHost && localizer;
			ulong[] targets = new ulong[recipients.Count];
			void SendPart(byte[] message)
			{
				for (int i = recipients.Count - 1; i >= 0; i--)
				{
					Subscriber target = recipients[i];
					if (target.needsSnapshot || !subscribers.TryGetValue(target.client, out Subscriber current) ||
					    current != target || !SyncBus.MayHavePeer(target.client))
						recipients.RemoveAt(i);
				}

				for (int i = 0; i < recipients.Count; i++) targets[i] = recipients[i].client;
				mapEvent.RaiseToPeers(targets.AsSpan(0, recipients.Count), message);
			}

			buildingSnapshot = true;
			try
			{
				Dictionary<uint, List<VisualKeyframe>> byOwner = new() { [graph.Owner] = new() };
				HashSet<VisualKeyframe> selected = new();
				List<VisualKeyframe> held = new(localizer.Map.Keyframes);
				held.Sort((a, b) => a.timestampNs.CompareTo(b.timestampNs));
				double deadline = Time.realtimeSinceStartupAsDouble + SnapshotSelectionSeconds;
				foreach (VisualKeyframe k in held)
				{
					if (localizer.Map.Holds(k) && (k.shared || SightsEnough(k) && AddsCoverage(k, selected)))
					{
						if (!k.shared) selected.Add(k);
						if (!byOwner.TryGetValue(k.owner, out List<VisualKeyframe> list)) byOwner[k.owner] = list = new();
						list.Add(k);
					}

					if (Time.realtimeSinceStartupAsDouble < deadline) continue;
					await Awaitable.NextFrameAsync(cancellation);
					if (!Current()) return;
					deadline = Time.realtimeSinceStartupAsDouble + SnapshotSelectionSeconds;
				}

				// Even an empty map needs part zero to replace the joiner's previous map.
				int parts = 0;
				foreach (List<VisualKeyframe> viewsForOwner in byOwner.Values)
					parts += math.max(1, (viewsForOwner.Count + ViewsPerMessage - 1) / ViewsPerMessage);

				int part = 0, bytes = 0, viewCount = 0;
				List<VisualKeyframe> sending = new(ViewsPerMessage);
				foreach ((uint owner, List<VisualKeyframe> list) in byOwner)
				{
					for (int start = 0; start < math.max(1, list.Count); start += ViewsPerMessage)
					{
						sending.Clear();
						for (int i = start; i < math.min(start + ViewsPerMessage, list.Count); i++)
							if (localizer.Map.Holds(list[i])) sending.Add(list[i]);

						byte[] message = await BuildAsync(KindSnapshot, part++, parts, owner, sending);
						if (!Current()) return;
						SendPart(message);
						if (!Current() || recipients.Count == 0) return;
						if (recipients.Count == subscribers.Count)
							foreach (VisualKeyframe sent in sending) sent.shared = true;
						bytes += message.Length;
						viewCount += sending.Count;
					}
				}

				// The final graph makes the snapshot available to alignment.
				await Awaitable.NextFrameAsync(cancellation);
				if (!Current()) return;
				byte[] graphMessage = graph.Encode(HeaderBytes);
				SyncBytes.Write(graphMessage, 0, Magic);
				SyncBytes.Write(graphMessage, sizeof(uint), sentEpoch);
				graphMessage[KindOffset] = KindGraph;
				SyncBytes.Write(graphMessage, PartsOffset, (ushort)parts);
				SyncBytes.Write(graphMessage, OwnerOffset, graph.Owner);
				SendPart(graphMessage);
				if (Current() && recipients.Count > 0)
					outcome($"MapSync: sending {recipients.Count} clients the map, {viewCount} views from {byOwner.Count} headsets and {graph.KnotCount} knots, {graph.EdgeCount} edges in {(bytes + graphMessage.Length) / 1024} KB");
			}
			finally
			{
				buildingSnapshot = false;
			}
		}

		// ---- a joiner --------------------------------------------------------------

		/// <summary>Whether this joiner holds the authority's map, to align against.</summary>
		public bool HasHostMap { get; private set; }

		/// <summary>Snapshot views have replaced the local map but their graph is incomplete, including during a retry.</summary>
		public bool HasPartialHostMap { get; private set; }

		/// <summary>Raised when the authority's whole map has replaced this joiner's.</summary>
		public event Action HostMapReceived = delegate { };

		private ushort hostEpoch;
		private int nextSnapshotPart;
		private int snapshotParts;

		/// <summary>The <see cref="Epoch"/> of the authority's map this joiner holds or is receiving.</summary>
		public ushort HostEpoch => hostEpoch;

		private float nextRequest;
		private float nextKeepAlive;
		private bool applying;
		// this joiner has asked for the authority's map this session
		private bool asked;

		private void UpdateJoiner()
		{
			if (!HasHostMap && !decoding && Time.unscaledTime >= nextRequest)
			{
				nextRequest = Time.unscaledTime + RequestRetry;
				nextKeepAlive = Time.unscaledTime + KeepAliveSeconds;
				asked = true;
				requestEvent.Raise(new[] { RequestSnapshot });
			}
			else if (Time.unscaledTime >= nextKeepAlive)
			{
				nextKeepAlive = Time.unscaledTime + KeepAliveSeconds;
				requestEvent.Raise(new[] { RequestKeepAlive });
			}
		}

		// ---- what everyone receives --------------------------------------------------

		// each owner's landmark ids as this map's, and the views already merged (by owner and capture time)
		private readonly Dictionary<uint, Dictionary<int, int>> idsByOwner = new();
		private readonly HashSet<(uint owner, long timestamp)> views = new();

		private void OnMap(ulong sender, byte[] message)
		{
			if (!SyncBus.Active || message.Length < HeaderBytes || SyncBytes.Read<uint>(message, 0) != Magic) return;
			// the bus delivers a headset's own back to it
			if (sender == SyncBus.LocalClientId) return;
			// a joiner that never asked for the map (it has no camera to match with) holds nothing these add to
			if (IsJoiner && !asked && message[KindOffset] is KindViews or KindDepths) return;
			arrived.Enqueue(message);
			if (!decoding) DecodeArrived().RunUntilCancelled();
		}

		// messages waiting to decode: one at a time, in the order they came, so a few views
		// never land before the snapshot they follow
		private readonly Queue<byte[]> arrived = new();
		private bool decoding;
		// other headsets' views that came before the authority's map: merged after it
		private readonly List<(ushort epoch, uint owner, VisualMapData data)> early = new();
		private readonly List<(int precedingViews, byte[] message)> earlyDepths = new();

		private async Awaitable DecodeArrived()
		{
			decoding = true;
			try
			{
				while (arrived.Count > 0)
				{
					byte[] message = arrived.Dequeue();
					if (message[KindOffset] == KindGraph)
					{
						if (ApplyGraph(message)) await FinishSnapshot(session);
						continue;
					}

					if (message[KindOffset] == KindForget)
					{
						if (localizer && SyncBus.Active) Forget(SyncBytes.Read<uint>(message, OwnerOffset));
						continue;
					}

					if (message[KindOffset] == KindDepths)
					{
						ApplyDepths(message);
						continue;
					}

					bool snapshot = message[KindOffset] == KindSnapshot;
					if (snapshot)
					{
						if (!IsJoiner) continue;
						// A failed transfer can leave later parts queued ahead of the retry.
						if (nextSnapshotPart == 0 && SyncBytes.Read<ushort>(message, PartOffset) != 0)
						{
							if (HasHostMap && SyncBytes.Read<ushort>(message, sizeof(uint)) != hostEpoch) RetrySnapshot();
							continue;
						}
					}

					int knotSize = SyncBytes.Size<PoseMessage>();
					int knotCount = SyncBytes.Read<ushort>(message, KnotsOffset);
					int headerEnd = HeaderBytes + knotCount * knotSize;
					if (message.Length < headerEnd)
					{
						if (snapshot) RetrySnapshot();
						continue;
					}
					int receivedSession = session;

					VisualMapData data;
					await Awaitable.BackgroundThreadAsync();
					try
					{
						using AndroidTrace trace = new("VisualMapSync.Decode");
						data = VisualMapCodec.Decode(message, headerEnd, ViewsPerMessage);
					}
					finally
					{
						await Awaitable.MainThreadAsync();
					}

					if (receivedSession == session) Apply(message, data, knotCount);
				}
			}
			finally
			{
				decoding = false;
			}
		}

		private void Apply(byte[] message, VisualMapData data, int knotCount)
		{
			using AndroidTrace trace = new("VisualMapSync.Apply");
			if (!localizer || !SyncBus.Active) return;
			ushort messageEpoch = SyncBytes.Read<ushort>(message, sizeof(uint));
			byte kind = message[KindOffset];
			uint owner = SyncBytes.Read<uint>(message, OwnerOffset);
			if (data == null)
			{
				Debug.LogWarning($"{logTag} a map message didn't decode ({message.Length} bytes)");
				if (kind == KindSnapshot) RetrySnapshot();
				return;
			}

			if (kind == KindSnapshot)
			{
				int part = SyncBytes.Read<ushort>(message, PartOffset);
				int parts = SyncBytes.Read<ushort>(message, PartsOffset);
				if (part >= parts)
				{
					RetrySnapshot();
					return;
				}

				// still arriving: it isn't asked for again meanwhile
				nextRequest = Time.unscaledTime + RequestRetry;
				if (part == 0)
				{
					// whatever was held is replaced, and this one isn't whole until its graph lands
					HasHostMap = false;
					applying = true;
					try
					{
						localizer.Map.Clear();
					}
					finally
					{
						applying = false;
					}

					idsByOwner.Clear();
					views.Clear();
					hostEpoch = messageEpoch;
					snapshotParts = parts;
					nextSnapshotPart = 0;
				}

				if (part != nextSnapshotPart || parts != snapshotParts || messageEpoch != hostEpoch)
				{
					RetrySnapshot();
					return;
				}

				ApplyKnots(message, knotCount);
				Merge(owner, data, false);
				nextSnapshotPart++;
				return;
			}

			if (IsJoiner && !HasHostMap)
			{
				ApplyKnots(message, knotCount);
				if (early.Count < MaxEarlyMessages) early.Add((messageEpoch, owner, data));
				return;
			}

			// views of a map that has since been replaced: its snapshot is on the way
			if (messageEpoch != CurrentEpoch) return;
			ApplyKnots(message, knotCount);
			Merge(owner, data, true);
		}

		private void RetrySnapshot()
		{
			HasHostMap = false;
			nextSnapshotPart = 0;
			nextRequest = 0;
		}

		// The graph closes the snapshot only after all the views arrived in order.
		private bool ApplyGraph(byte[] message)
		{
			using AndroidTrace trace = new("VisualMapSync.ApplyGraph");
			if (!localizer || !IsJoiner || nextSnapshotPart == 0 || SyncBytes.Read<ushort>(message, sizeof(uint)) != hostEpoch) return false;
			int parts = SyncBytes.Read<ushort>(message, PartsOffset);
			if (parts != snapshotParts || parts != nextSnapshotPart || !graph.Decode(message, HeaderBytes))
			{
				Debug.LogWarning($"{logTag} incomplete map ({nextSnapshotPart}/{parts} parts) or invalid graph");
				RetrySnapshot();
				return false;
			}

			localizer.Map.RefreshPlacement();
			outcome($"MapSync: received {localizer.Map.Count} views in {parts} parts, {graph.KnotCount} knots and {graph.EdgeCount} edges");
			return true;
		}

		private async Awaitable FinishSnapshot(int receivedSession)
		{
			CancellationToken cancellation = localizer.destroyCancellationToken;
			// A later view may carry a newer depth for an existing landmark. Replay both kinds in arrival order.
			int view = 0, depth = 0;
			while (view < early.Count || depth < earlyDepths.Count)
			{
				bool applyDepth = depth < earlyDepths.Count && earlyDepths[depth].precedingViews == view;
				if (!applyDepth || depth % ViewsPerMessage == 0) await Awaitable.NextFrameAsync(cancellation);
				if (receivedSession != session || nextSnapshotPart == 0 || !IsJoiner) return;
				if (applyDepth)
				{
					ApplyDepths(earlyDepths[depth++].message, true);
					continue;
				}

				(ushort epochThen, uint ownerThen, VisualMapData dataThen) = early[view++];
				if (epochThen == hostEpoch) Merge(ownerThen, dataThen, true);
			}
			early.Clear();
			earlyDepths.Clear();
			nextSnapshotPart = 0;
			HasPartialHostMap = false;
			HasHostMap = true;
			HostMapReceived.Invoke();
		}

		// where the sender's knots were when it sent these: until a solve says otherwise
		private void ApplyKnots(byte[] message, int knotCount)
		{
			int knotSize = SyncBytes.Size<PoseMessage>();
			for (int i = 0; i < knotCount; i++)
			{
				PoseMessage knot = SyncBytes.Read<PoseMessage>(message, HeaderBytes + i * knotSize);
				ulong node = KnotKeys.Node(knot.key);
				if (!track.HasOtherWorld(node)) track.SetOtherWorld(node, new Pose4(knot.transform.xyz, knot.transform.w));
			}
		}

		private void Merge(uint owner, VisualMapData data, bool matchAgainstOwn)
		{
			if (graph.IsForgotten(owner)) return;
			data.owner = owner;
			// a view sent whole and then again as it settled is merged once
			data.keyframes.RemoveAll(k => !views.Add((owner, k.timestampNs)));
			if (!idsByOwner.TryGetValue(owner, out Dictionary<int, int> ids)) idsByOwner[owner] = ids = new();
			List<VisualKeyframe> added = localizer.Map.Merge(data, pose => pose, Quaternion.identity, localizer.PixelSigma, ids, true);
			localizer.Map.RefreshPlacement(added);
			if (!matchAgainstOwn) return;
			foreach (VisualKeyframe view in added) graph.AddReceived(view);
		}
	}
}
