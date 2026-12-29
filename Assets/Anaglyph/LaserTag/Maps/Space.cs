using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Matches;
using UnityEngine;

namespace Anaglyph.LaserTag.Maps
{
	internal struct CachedGuid
	{
		private string source;
		private Guid value;

		public Guid Read(string text)
		{
			if (source == text) return value;
			Guid.TryParseExact(text, "N", out value);
			source = text;
			return value;
		}
	}

	/// <summary>
	/// A physical room as this device knows it: the maps arranged in it, and a visual map kept
	/// beside the file that aligns to it. Only a space with placed objects is saved.
	/// Poses are in the space's frame, which is the aligned world frame. <see cref="frameId"/> changes whenever stored poses stop meaning the same place.
	/// </summary>
	[Serializable]
	public class Space
	{
		public const int SchemaVersion = 3;
		public const int MaxNameLength = 40;

		public int schemaVersion = SchemaVersion;
		public string id;
		public string name;
		public string frameId;
		public long lastUsed;
		public MatchSettings matchSettings = MatchSettings.DemoGame();
		public List<Map> maps = new();
		/// <summary>Wi-Fi access points this device was connected to while aligned here, in the order it first met them.</summary>
		public List<string> accessPoints = new();

		public const string GeneratedNamePrefix = "Space ";
		public const int MaxAccessPoints = 8;
		private const int PriorityOfBeingAtItsAccessPoint = 4;

		/// <summary>The player named it: not blank, and not a generated "Space N".</summary>
		public bool HasGivenName => !string.IsNullOrEmpty(name) &&
			!(name.StartsWith(GeneratedNamePrefix) && int.TryParse(name.Substring(GeneratedNamePrefix.Length), out _));

		public bool HasPlacedObjects
		{
			get
			{
				foreach (Map map in maps) if (map.HasObjects) return true;
				return false;
			}
		}

		/// <summary>How much the player made of it: a name they gave it, objects they placed. Of the spaces that look like a room, the highest is tried first.</summary>
		public int Priority => (HasGivenName ? 1 : 0) + (HasPlacedObjects ? 1 : 0);

		/// <summary><see cref="Priority"/> for a device connected to <paramref name="accessPoint"/> (null for none): a space known at it comes before any that is not.</summary>
		public int PriorityAt(string accessPoint) =>
			Priority + (accessPoint != null && accessPoints.Contains(accessPoint) ? PriorityOfBeingAtItsAccessPoint : 0);

		/// <returns>Whether the list changed.</returns>
		public bool NoteAccessPoint(string accessPoint)
		{
			if (string.IsNullOrEmpty(accessPoint) || accessPoints.Contains(accessPoint)) return false;
			accessPoints.Add(accessPoint);
			if (accessPoints.Count > MaxAccessPoints) accessPoints.RemoveAt(0);
			return true;
		}

		[NonSerialized] private CachedGuid cachedId, cachedFrameId;
		public Guid Id => cachedId.Read(id);
		public Guid FrameId => cachedFrameId.Read(frameId);
		public SpaceFrame Frame => new(Id, FrameId);

		public Space Copy()
		{
			Space copy = (Space)MemberwiseClone();
			copy.accessPoints = new(accessPoints);
			copy.maps = new(maps.Count);
			foreach (Map map in maps) copy.maps.Add(map.Copy());
			return copy;
		}

		public static string NewId() => Guid.NewGuid().ToString("N");

		public static Space Create(string name) => new()
		{
			id = NewId(), name = name ?? "", frameId = NewId(), lastUsed = DateTime.UtcNow.Ticks
		};

		public Map FindMap(string mapId)
		{
			foreach (Map map in maps) if (map.id == mapId) return map;
			return null;
		}

		/// <summary>
		/// Makes a loaded or received document usable: each bad entry is dropped with a warning
		/// and the rest is kept. Only <see cref="id"/> is beyond repair; the caller checks it.
		/// </summary>
		public void Sanitize()
		{
			string where = $"space {id}";
			schemaVersion = SchemaVersion;
			name ??= "";
			if (name.Length > MaxNameLength) name = name.Substring(0, MaxNameLength);
			if (!ValidId(frameId))
			{
				frameId = NewId();
				Debug.LogWarning($"[{nameof(Space)}] {where} had no valid frame id: assigned a new one");
			}
			if (lastUsed < 0) lastUsed = 0;
			if (matchSettings.winCondition == WinCondition.None) matchSettings = MatchSettings.DemoGame();
			maps ??= new();
			accessPoints ??= new();
			accessPoints.RemoveAll(string.IsNullOrEmpty);
			if (accessPoints.Count > MaxAccessPoints) accessPoints.RemoveRange(0, accessPoints.Count - MaxAccessPoints);

			HashSet<string> mapIds = new();
			DropWhere(maps, where, "map", map => map == null ? "null" : !ValidId(map.id) ? "invalid id" : !mapIds.Add(map.id) ? "duplicate id" : null);
			foreach (Map map in maps) map.Sanitize($"{where}, map {map.id}");
		}

		internal static void DropWhere<T>(List<T> list, string where, string kind, Func<T, string> problem)
		{
			for (int i = list.Count - 1; i >= 0; i--)
			{
				string why = problem(list[i]);
				if (why == null) continue;
				Debug.LogWarning($"[{nameof(Space)}] {where}: dropped {kind} {i} ({why})");
				list.RemoveAt(i);
			}
		}

		public static bool ValidId(string value) => value != null && Guid.TryParseExact(value, "N", out Guid guid) && guid != Guid.Empty;
		public static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
		public static bool ValidPosition(Vector3 position) => Finite(position.x) && Finite(position.y) && Finite(position.z);
		public static bool ValidPose(Pose pose) => ValidPosition(pose.position) &&
			Finite(pose.rotation.x) && Finite(pose.rotation.y) && Finite(pose.rotation.z) && Finite(pose.rotation.w) &&
			Mathf.Abs(Quaternion.Dot(pose.rotation, pose.rotation) - 1f) < .01f;
	}

	/// <summary>An arrangement of objects in a space, in the space's frame.</summary>
	[Serializable]
	public class Map
	{
		public string id;
		public string name;
		public long lastUsed;
		public List<MapObjectRecord> objects = new();
		public List<WallNode> wallNodes = new();
		public List<WallSegment> wallSegments = new();

		[NonSerialized] private CachedGuid cachedId;
		public Guid Id => cachedId.Read(id);
		public bool HasObjects => objects.Count > 0 || wallSegments.Count > 0;

		public Map Copy()
		{
			Map copy = (Map)MemberwiseClone();
			copy.objects = new(objects);
			copy.wallNodes = new(wallNodes);
			copy.wallSegments = new(wallSegments);
			return copy;
		}

		public static Map Create(string name) => new() { id = Space.NewId(), name = name ?? "", lastUsed = DateTime.UtcNow.Ticks };

		public void Sanitize(string where)
		{
			name ??= "";
			if (name.Length > Space.MaxNameLength) name = name.Substring(0, Space.MaxNameLength);
			if (lastUsed < 0) lastUsed = 0;
			objects ??= new();
			Space.DropWhere(objects, where, "object", record => string.IsNullOrEmpty(record.prefabId) ? "no prefab id"
				: !Space.ValidPose(record.pose) ? "invalid pose" : null);

			wallNodes ??= new();
			wallSegments ??= new();
			HashSet<int> nodeIds = new();
			Space.DropWhere(wallNodes, where, "wall node", node => node.id == 0 ? "no id"
				: !Space.ValidPosition(node.position) ? "invalid position" : !nodeIds.Add(node.id) ? "duplicate id" : null);
			HashSet<(int, int)> joined = new();
			Space.DropWhere(wallSegments, where, "wall segment", segment => !nodeIds.Contains(segment.from) || !nodeIds.Contains(segment.to) ? "missing node"
				: segment.from == segment.to ? "joins a node to itself" : !WallSegment.ValidHeight(segment.height) ? "invalid height"
				: !joined.Add(segment.Key) ? "duplicate" : null);
		}
	}

	/// <summary>A wall endpoint. Ids are unique within a map; 0 means none.</summary>
	[Serializable]
	public struct WallNode : IEquatable<WallNode>
	{
		public int id;
		public Vector3 position;

		public readonly bool Equals(WallNode other) => id == other.id && position.Equals(other.position);
	}

	/// <summary>A wall standing between two <see cref="WallNode"/>s, rising <see cref="height"/> above each.</summary>
	[Serializable]
	public struct WallSegment : IEquatable<WallSegment>
	{
		public const float MinHeight = .1f;
		public const float MaxHeight = 5f;

		public int from;
		public int to;
		public float height;

		public readonly bool Equals(WallSegment other) =>
			from == other.from && to == other.to && height.Equals(other.height);

		public bool Joins(int node) => from == node || to == node;
		public bool Joins(int a, int b) => (from == a && to == b) || (from == b && to == a);
		/// <summary>The same for either direction.</summary>
		public (int, int) Key => from < to ? (from, to) : (to, from);
		public static bool ValidHeight(float height) => Space.Finite(height) && height >= MinHeight && height <= MaxHeight;
	}

	[Serializable]
	public struct MapObjectRecord
	{
		public string prefabId;
		public Pose pose;
	}

	/// <summary>The space and frame a device is aligned in. Peers in different frames do not share scans or readiness.</summary>
	public readonly struct SpaceFrame : IEquatable<SpaceFrame>
	{
		public readonly Guid spaceId;
		public readonly Guid frameId;
		public SpaceFrame(Guid spaceId, Guid frameId) { this.spaceId = spaceId; this.frameId = frameId; }
		public bool IsSet => spaceId != Guid.Empty && frameId != Guid.Empty;
		public bool Equals(SpaceFrame other) => spaceId == other.spaceId && frameId == other.frameId;
		public override bool Equals(object obj) => obj is SpaceFrame other && Equals(other);
		public override int GetHashCode() => HashCode.Combine(spaceId, frameId);
		public static bool operator ==(SpaceFrame a, SpaceFrame b) => a.Equals(b);
		public static bool operator !=(SpaceFrame a, SpaceFrame b) => !a.Equals(b);
	}
}
