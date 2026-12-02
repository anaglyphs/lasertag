using System;
using System.Collections.Generic;
using Anaglyph.Netcode.SyncVariables;

namespace Anaglyph.XR.SharedSpaces
{
	/// <summary>
	/// An authority with no rig has no frame of its own and can make no anchor, so it names one
	/// headset to stand in for it: while the authority's map is empty that headset's frame becomes
	/// everyone's, and it shares the session anchor. The authority goes on keeping the map, the
	/// graph and the scan, so a stand-in that leaves takes nothing with it: the next headset is named.
	/// </summary>
	public sealed class FrameStandIn : IDisposable
	{
		public struct Assignment
		{
			public ulong client;
			/// <summary>The authority's map as it stood when this was named: a headset still holding an earlier one waits for it.</summary>
			public ushort mapEpoch;
			public bool assigned;
		}

		private readonly SyncVariable<Assignment> assignment = new("colocation.visual.standIn") { AcceptedRequests = SyncEndpoint.RequestSource.Nobody };
		private readonly SyncEvent frameLost = new("colocation.visual.standIn.frameLost", EventRoute.ToAuthority);
		private bool standInLostItsFrame;

		public FrameStandIn()
		{
			assignment.Register();
			frameLost.Register();
			frameLost.Received += OnFrameLost;
		}

		public void Dispose()
		{
			frameLost.Received -= OnFrameLost;
			frameLost.Unregister();
			assignment.Unregister();
		}

		public Assignment Current => assignment.Value;

		/// <summary>This headset is the one named, in a session it doesn't run.</summary>
		public bool IsThisHeadset => SyncBus.Active && !SyncBus.IsAuthority && Current.assigned && Current.client == SyncBus.LocalClientId;

		/// <summary>
		/// The authority: names <paramref name="chosen"/> for its map as it stands. True from
		/// <paramref name="startsOver"/> when the headset is newly named or lost the frame it founded:
		/// whatever an earlier founding left with the authority is in a frame no one holds.
		/// False when there is no one to name.
		/// </summary>
		public bool TryChoose(IEnumerable<ulong> candidates, out ulong chosen, out bool startsOver)
		{
			Assignment now = assignment.Value;
			ulong? pick = Choose(now.assigned ? now.client : null, candidates);
			chosen = pick ?? 0;
			startsOver = pick.HasValue && (!now.assigned || now.client != chosen || standInLostItsFrame);
			standInLostItsFrame = false;
			return pick.HasValue;
		}

		/// <summary>The one already named while it is still a candidate, else the lowest candidate.</summary>
		public static ulong? Choose(ulong? current, IEnumerable<ulong> candidates)
		{
			ulong? lowest = null;
			foreach (ulong candidate in candidates)
			{
				if (candidate == current) return current;
				if (!lowest.HasValue || candidate < lowest.Value) lowest = candidate;
			}

			return lowest;
		}

		public void Assign(ulong client, ushort mapEpoch) =>
			assignment.Value = new Assignment { client = client, mapEpoch = mapEpoch, assigned = true };

		public void Withdraw()
		{
			if (SyncBus.IsAuthority && assignment.Value.assigned) assignment.Value = default;
		}

		/// <summary>The stand-in: the frame it founded is gone with nothing shared to find it by.</summary>
		public void ReportFrameLost() => frameLost.Raise();

		private void OnFrameLost(ulong sender)
		{
			Assignment now = assignment.Value;
			if (SyncBus.IsAuthority && now.assigned && now.client == sender) standInLostItsFrame = true;
		}
	}
}
