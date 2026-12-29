using System;
using System.Collections.Generic;
using Anaglyph.Netcode.SyncVariables;
using Unity.Collections;
using UnityEngine;

namespace Anaglyph.LaserTag.Maps
{
	/// <summary>
	/// Commits the list that precedes it on the bus: whoever sees a header sees the objects
	/// it describes. <see cref="revision"/> is new on every publish;
	/// <see cref="mapRevision"/> is new each time a map is shown and scopes edit requests.
	/// </summary>
	public struct SpaceHeader
	{
		public Guid spaceId;
		public FixedString64Bytes spaceName;
		public Guid frameId;
		public Guid mapId;
		public FixedString64Bytes mapName;
		public Guid mapRevision;
		public Guid revision;
		public bool changing;
	}

	/// <summary>
	/// The session's space on the wire. The host publishes the shown space and map: the
	/// objects, then the header that commits them, both on the bus's ordered channel. Clients
	/// render whatever the header describes and can keep a local copy once aligned.
	/// </summary>
	public sealed class SpaceSync
	{
		private struct ObjectRecord : IEquatable<ObjectRecord>
		{
			public FixedString64Bytes prefabId;
			public Pose pose;

			public readonly bool Equals(ObjectRecord other) => prefabId.Equals(other.prefabId) &&
				pose.position.Equals(other.pose.position) && pose.rotation.Equals(other.pose.rotation);
		}

		private readonly SpaceManager manager;
		private readonly SyncList<ObjectRecord> objects = new("space.objects");
		private readonly SyncList<WallNode> wallNodes = new("space.wall.nodes");
		private readonly SyncList<WallSegment> wallSegments = new("space.wall.segments");
		private readonly SyncVariable<SpaceHeader> header = new("space.header");
		private readonly List<ObjectRecord> placements = new();

		public SpaceSync(SpaceManager manager) => this.manager = manager;

		public SpaceHeader Header => header.Value;

		public void Register()
		{
			// only the host writes
			objects.AcceptedRequests = SyncEndpoint.RequestSource.Nobody;
			wallNodes.AcceptedRequests = SyncEndpoint.RequestSource.Nobody;
			wallSegments.AcceptedRequests = SyncEndpoint.RequestSource.Nobody;
			header.AcceptedRequests = SyncEndpoint.RequestSource.Nobody;
			objects.Register();
			wallNodes.Register();
			wallSegments.Register();
			header.Register();
			header.Changed += OnHeaderChanged;
			header.Synced += OnHeaderSynced;
		}

		public void Unregister()
		{
			header.Synced -= OnHeaderSynced;
			header.Changed -= OnHeaderChanged;
			header.Unregister();
			wallSegments.Unregister();
			wallNodes.Unregister();
			objects.Unregister();
		}

		// ------- host -------------------------------------------------

		// The authoritative lists are unchanged. A fresh header ends the requesting client's preview.
		public void ReaffirmMap()
		{
			SpaceHeader value = header.Value;
			value.revision = Guid.NewGuid();
			header.Value = value;
		}

		public void Publish(Space space, Map map, Guid mapRevision, bool changing)
		{
			if (!SyncBus.Active || !SyncBus.IsAuthority) return;
			SpaceHeader previous = header.Value;
			bool replace = space == null || previous.mapRevision != mapRevision;
			placements.Clear();
			if (map != null)
				foreach (MapObjectRecord record in map.objects)
				{
					ObjectRecord entry = new() { pose = record.pose };
					entry.prefabId.CopyFromTruncated(record.prefabId ?? "");
					placements.Add(entry);
				}
			bool changed = PublishList(objects, placements, replace);
			changed |= PublishList(wallNodes, map?.wallNodes, replace);
			changed |= PublishList(wallSegments, map?.wallSegments, replace);
			if (space == null)
			{
				header.Value = default;
				return;
			}
			SpaceHeader value = new()
			{
				spaceId = space.Id, frameId = space.FrameId,
				mapId = map?.Id ?? Guid.Empty, mapRevision = mapRevision, changing = changing
			};
			value.spaceName.CopyFromTruncated(space.name ?? "");
			value.mapName.CopyFromTruncated(map?.name ?? "");
			if (!changed && !replace && value.spaceId == previous.spaceId && value.frameId == previous.frameId &&
				value.mapId == previous.mapId && value.changing == previous.changing &&
				value.spaceName.Equals(previous.spaceName) && value.mapName.Equals(previous.mapName)) return;
			value.revision = Guid.NewGuid();
			header.Value = value;
		}

		private static bool PublishList<T>(SyncList<T> target, List<T> source, bool replace)
			where T : unmanaged, IEquatable<T>
		{
			int count = source?.Count ?? 0;
			bool changed = target.Count != count;
			if ((replace || count == 0) && target.Count > 0) target.Clear();
			for (int i = 0; i < count; i++)
			{
				T item = source[i];
				if (i == target.Count) target.Add(item);
				else if (target[i].Equals(item)) continue;
				else if (target.Count > count && target[i + 1].Equals(item)) target.RemoveAt(i);
				else target.Set(i, item);
				changed = true;
			}
			while (target.Count > count) target.RemoveAt(target.Count - 1);
			return changed;
		}

		// ------- client -----------------------------------------------

		private void OnHeaderChanged(SpaceHeader _, SpaceHeader value) => Receive(value);
		private void OnHeaderSynced() => Receive(header.Value);

		// the document the header commits, sanitized like anything else that enters from outside
		private void Receive(SpaceHeader value)
		{
			if (!SyncBus.Active || SyncBus.IsAuthority) return;
			if (value.spaceId == Guid.Empty)
			{
				manager.ShowSessionSpace(null, Guid.Empty, false);
				return;
			}
			Space space = new()
			{
				id = value.spaceId.ToString("N"), name = value.spaceName.ToString(), frameId = value.frameId.ToString("N"),
				lastUsed = DateTime.UtcNow.Ticks
			};
			if (value.mapId != Guid.Empty)
			{
				Map map = new() { id = value.mapId.ToString("N"), name = value.mapName.ToString(), lastUsed = DateTime.UtcNow.Ticks };
				foreach (ObjectRecord record in objects) map.objects.Add(new MapObjectRecord { prefabId = record.prefabId.ToString(), pose = record.pose });
				map.wallNodes.AddRange(wallNodes);
				map.wallSegments.AddRange(wallSegments);
				space.maps.Add(map);
			}
			space.Sanitize();
			manager.ShowSessionSpace(space, value.mapRevision, value.changing);
		}
	}
}
