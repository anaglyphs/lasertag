using System;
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
	/// render whatever the header describes and never save it.
	/// </summary>
	public sealed class SpaceSync
	{
		private struct ObjectRecord
		{
			public FixedString64Bytes prefabId;
			public Pose pose;
		}

		private readonly SpaceManager manager;
		private readonly SyncList<ObjectRecord> objects = new("space.objects");
		private readonly SyncList<WallNode> wallNodes = new("space.wall.nodes");
		private readonly SyncList<WallSegment> wallSegments = new("space.wall.segments");
		private readonly SyncVariable<SpaceHeader> header = new("space.header");
		private string published;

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
			SyncBus.Deactivated += OnDeactivated;
		}

		public void Unregister()
		{
			SyncBus.Deactivated -= OnDeactivated;
			header.Synced -= OnHeaderSynced;
			header.Changed -= OnHeaderChanged;
			header.Unregister();
			wallSegments.Unregister();
			wallNodes.Unregister();
			objects.Unregister();
		}

		private void OnDeactivated() => published = null;

		// ------- host -------------------------------------------------

		// The authoritative lists are unchanged. A fresh header ends the requesting client's preview.
		public void ReaffirmMap()
		{
			SpaceHeader value = header.Value;
			value.revision = Guid.NewGuid();
			header.Value = value;
		}

		/// <summary>Puts the shown space on the wire when anything in it changed since the last publish.</summary>
		public void Publish(Space space, Map map, Guid mapRevision, bool changing)
		{
			if (!SyncBus.Active || !SyncBus.IsAuthority) return;
			string wire = space == null ? "" :
				$"{space.id}|{space.frameId}|{space.name}|{JsonUtility.ToJson(map)}|{mapRevision}|{changing}";
			if (wire == published) return;
			published = wire;
			objects.Clear();
			wallNodes.Clear();
			wallSegments.Clear();
			if (space == null)
			{
				header.Value = default;
				return;
			}
			if (map != null)
				foreach (MapObjectRecord record in map.objects)
				{
					ObjectRecord entry = new() { pose = record.pose };
					entry.prefabId.CopyFromTruncated(record.prefabId ?? "");
					objects.Add(entry);
				}
			if (map != null)
			{
				foreach (WallNode node in map.wallNodes) wallNodes.Add(node);
				foreach (WallSegment segment in map.wallSegments) wallSegments.Add(segment);
			}
			SpaceHeader value = new()
			{
				spaceId = space.Id, frameId = space.FrameId,
				mapId = map?.Id ?? Guid.Empty, mapRevision = mapRevision, revision = Guid.NewGuid(), changing = changing
			};
			value.spaceName.CopyFromTruncated(space.name ?? "");
			value.mapName.CopyFromTruncated(map?.name ?? "");
			header.Value = value;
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
