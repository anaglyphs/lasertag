using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Pool;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>
	/// A map on its way to or from disk: only what localization reads. Per keyframe the
	/// features that sight a usable landmark plus the strongest ones retrieval ranks by,
	/// with int8 descriptors; per landmark its reference ray and inverse depth, since
	/// established landmarks are frozen. Poses are relative to the graph's knots, which come
	/// with them, so a map loaded goes on moving as the one that was saved did.
	/// </summary>
	public sealed class VisualMapData
	{
		public sealed class Keyframe
		{
			public Pose camera;
			public PinholeCamera intrinsics;
			public long timestampNs;
			public bool original;
			/// <summary>The knot it hangs off, under its name on every headset.</summary>
			public ulong node;
			/// <summary>The headset whose tracking made it.</summary>
			public uint owner;
			public int count;
			/// <summary>In a snapshot, the row of the view's own arrays each feature is: those are shared, never written. Null when they hold these features alone.</summary>
			public int[] rows;
			public float2[] keypoints;
			public float[] scores;
			public half[] descriptors;
			/// <summary>Per feature, the landmark id it sights, or -1.</summary>
			public int[] landmarks;
			/// <summary>The words it shows (<see cref="VisualVocabulary.Bitset"/>), or null.</summary>
			public ulong[] probe;

			/// <summary>The row of <see cref="keypoints"/>, <see cref="scores"/> and <see cref="descriptors"/> feature i is.</summary>
			public int Row(int i) => rows != null ? rows[i] : i;
		}

		public struct Landmark
		{
			public int id;
			/// <summary>The reference camera's center and the unit direction to the landmark from it, storage frame.</summary>
			public float3 origin, direction;
			public float inverseDepth, inverseDepthSigma;
			/// <summary>As <see cref="Keyframe.node"/>.</summary>
			public ulong node;
			/// <summary>As <see cref="Keyframe.owner"/>: <see cref="id"/> means something only within its owner's.</summary>
			public uint owner;
		}

		/// <summary>The frame the poses are in.</summary>
		public string frameId = "";
		public long savedTicks;
		/// <summary>The vocabulary the probe bitsets were made with; 0 for none.</summary>
		public ulong vocabulary;
		/// <summary>The headset whose views these are, when sent between headsets.</summary>
		public uint owner;
		public readonly List<Keyframe> keyframes = new();
		public readonly List<Landmark> landmarks = new();
		/// <summary>The knots and edges the poses hang off, as the graph that holds them encodes them; saved only.</summary>
		public byte[] graph;
	}

	/// <summary>What a map file says about itself before its views are read: enough to rank it as a place.</summary>
	public sealed class VisualMapHeader
	{
		public string frameId;
		public long savedTicks;
		public ulong vocabulary;
		public int keyframes, landmarks;
		/// <summary>Per keyframe, the words it shows.</summary>
		public ulong[][] probes;
	}

	public static class VisualMapFile
	{
		public const string Extension = ".vmap";
		private const uint Magic = 0x50414D56; // VMAP
		private const int Version = 2;
		private const float PixelScale = 50f;
		private const int D = FeatureSet.DescriptorSize;

		// ---- snapshot ----------------------------------------------------------

		private const int LandmarkNotLookedUp = -2, SightsNothing = -1;

		// Retired ids can outnumber the live map many times over on a long walk.
		private static bool UseDenseIndex(int idLimit, int count) => idLimit <= Math.Max(1024, 4 * count);

		private static int RawSnapshotId(VisualMap map, int id) =>
			map.TryGetLandmark(id, out Landmark landmark) && landmark.references > 0 && landmark.IsUsable
				? landmark.ownerId : SightsNothing;

		/// <summary>
		/// The map as it stands, in the storage frame <paramref name="toStorage"/> maps world
		/// poses into (<paramref name="toStorageRotation"/> its rotation alone, for directions).
		/// Main thread: it reads the live map. Features are shared with the map, not copied, so
		/// any thread may read the result. With <paramref name="only"/>, those of its
		/// keyframes alone, with the landmarks they sight. With <paramref name="raw"/>, for another
		/// headset, poses go as they are relative to their node instead (its tracking's, whatever
		/// the graph does next), under the name <paramref name="wireNode"/> gives the node there,
		/// and landmarks by their owner's ids.
		/// </summary>
		public static VisualMapData Snapshot(VisualMap map, Func<Pose, Pose> toStorage, Quaternion toStorageRotation,
			IEnumerable<VisualKeyframe> only = null, Func<ulong, Pose, Pose> raw = null, Func<ulong, ulong> wireNode = null)
		{
			using AndroidTrace trace = new("VisualMap.Snapshot");
			VisualMapData data = new();
			if (only == null)
			{
				data.keyframes.Capacity = map.Count;
				data.landmarks.Capacity = map.LandmarkCount;
			}

			// Live updates often send just one view, even after the map has retired many landmark ids.
			using PooledObject<Dictionary<int, int>> lease = DictionaryPool<int, int>.Get(out Dictionary<int, int> selectedIds);
			int[] snapshotIds = only == null && UseDenseIndex(map.LandmarkIdLimit, map.LandmarkCount)
				? new int[map.LandmarkIdLimit] : null;
			bool indexAll = only == null && raw != null;
			if (indexAll)
			{
				// A full save visits every live landmark. Index their owner ids in one pass.
				if (snapshotIds != null) Array.Fill(snapshotIds, SightsNothing);
				foreach (Landmark landmark in map.Landmarks)
				{
					if (landmark.references <= 0 || !landmark.IsUsable) continue;
					int sighted = AddLandmark(data, map, landmark, toStorage, toStorageRotation, raw, wireNode);
					if (snapshotIds != null) snapshotIds[landmark.id] = sighted;
				}
			}
			else if (snapshotIds != null) Array.Fill(snapshotIds, LandmarkNotLookedUp);

			int SnapshotId(int id)
			{
				if (id < 0) return SightsNothing;
				if (snapshotIds != null && snapshotIds[id] != LandmarkNotLookedUp) return snapshotIds[id];
				if (indexAll) return RawSnapshotId(map, id);
				if (snapshotIds == null && selectedIds.TryGetValue(id, out int found)) return found;
				int sighted = map.TryGetLandmark(id, out Landmark landmark) && landmark.IsUsable
					? AddLandmark(data, map, landmark, toStorage, toStorageRotation, raw, wireNode)
					: SightsNothing;
				if (snapshotIds != null) snapshotIds[id] = sighted;
				else selectedIds.Add(id, sighted);
				return sighted;
			}

			int[] indexedIds = indexAll ? snapshotIds : null;
			Func<int, int> resolve = SnapshotId;
			foreach (VisualKeyframe k in only ?? map.Keyframes)
			{
				Pose camera = raw != null ? raw(k.node, k.cameraInNode) : toStorage(k.camera);
				data.keyframes.Add(CopyKeyframe(k, camera, wireNode?.Invoke(k.node) ?? 0, indexedIds, resolve));
			}

			return data;
		}

		public static async Awaitable<VisualMapData> SnapshotRawAsync(VisualMap map, Func<ulong, Pose, Pose> raw,
			Func<ulong, ulong> wireNode, CancellationToken token)
		{
			using AndroidTrace.Latency latency = new("VisualMap.Snapshot latency");
			int generation = map.Generation;
			VisualMapData data = new();
			int[] snapshotIds = Array.Empty<int>();
			int SparseId(int id) => RawSnapshotId(map, id);
			// Reuse the large landmark buffer on retries. A busy map can wait for the next save.
			for (int attempt = 0; attempt < 3; attempt++)
			{
				int revision = map.Revision;
				int viewCount = map.Count, landmarkCount = map.LandmarkCount, idLimit = map.LandmarkIdLimit;
				bool dense = UseDenseIndex(idLimit, landmarkCount);
				await Awaitable.BackgroundThreadAsync();
				try
				{
					using AndroidTrace prepare = new("VisualMap.SnapshotBuffers");
					data.keyframes.Clear();
					data.landmarks.Clear();
					if (data.keyframes.Capacity < viewCount) data.keyframes.Capacity = viewCount;
					if (data.landmarks.Capacity < landmarkCount) data.landmarks.Capacity = landmarkCount;
					if (dense)
					{
						if (snapshotIds.Length < idLimit) snapshotIds = new int[idLimit];
						Array.Fill(snapshotIds, SightsNothing);
					}
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}
				token.ThrowIfCancellationRequested();
				if (map.Generation != generation) return null;
				if (map.Revision != revision) continue;

				Func<int, int> resolve = dense ? null : SparseId;
				using IEnumerator<Landmark> landmarks = map.Landmarks.GetEnumerator();
				bool indexed = false;
				while (true)
				{
					await Awaitable.NextFrameAsync(token);
					token.ThrowIfCancellationRequested();
					if (map.Generation != generation) return null;
					// Check before advancing the enumerator, even after the last slice.
					if (map.Revision != revision) break;
					if (indexed && data.keyframes.Count == map.Count) return data;

					using AndroidTrace slice = new("VisualMap.Snapshot");
					long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 1000;
					int visited = 0;
					while (!indexed)
					{
						if (!landmarks.MoveNext())
						{
							indexed = true;
							break;
						}

						Landmark landmark = landmarks.Current;
						if (landmark.references > 0 && landmark.IsUsable)
						{
							int sighted = AddLandmark(data, map, landmark, null, Quaternion.identity, raw, wireNode);
							if (dense) snapshotIds[landmark.id] = sighted;
						}
						if (++visited % 128 == 0 && Stopwatch.GetTimestamp() >= deadline) break;
					}

					while (indexed && data.keyframes.Count < map.Count && Stopwatch.GetTimestamp() < deadline)
					{
						VisualKeyframe k = map.Keyframes[data.keyframes.Count];
						data.keyframes.Add(CopyKeyframe(k, raw(k.node, k.cameraInNode), wireNode(k.node), dense ? snapshotIds : null, resolve));
					}
				}
			}

			return null;
		}

		private static VisualMapData.Keyframe CopyKeyframe(VisualKeyframe k, Pose camera, ulong node, int[] indexedIds, Func<int, int> resolve)
		{
			Span<int> rows = stackalloc int[XFeatExtractor.MaxKeypoints];
			Span<int> sights = stackalloc int[XFeatExtractor.MaxKeypoints];
			// the features that sight a usable landmark, and the strongest retrieval ranks by
			int count = 0;
			for (int j = 0; j < k.features.Count; j++)
			{
				int id = k.landmarks[j];
				int sighted = id < 0 ? SightsNothing : indexedIds != null ? indexedIds[id] : resolve(id);
				if (sighted == SightsNothing && j >= VisualMap.RetrievalFeatures) continue;
				rows[count] = j;
				sights[count++] = sighted;
			}

			return new VisualMapData.Keyframe
			{
				camera = camera,
				intrinsics = k.intrinsics,
				timestampNs = k.timestampNs,
				original = k.original,
				node = node,
				owner = k.owner,
				count = count,
				rows = rows.Slice(0, count).ToArray(),
				keypoints = k.features.keypoints,
				scores = k.features.scores,
				descriptors = k.features.descriptors,
				landmarks = sights.Slice(0, count).ToArray(),
			};
		}

		private static int AddLandmark(VisualMapData data, VisualMap map, Landmark l, Func<Pose, Pose> toStorage, Quaternion toStorageRotation,
			Func<ulong, Pose, Pose> raw, Func<ulong, ulong> wireNode)
		{
			if (raw != null)
			{
				if (!l.hasWire)
				{
					Pose reference = raw(l.node, l.reference);
					l.wire = new VisualMapData.Landmark
					{
						id = l.ownerId,
						origin = reference.position,
						direction = reference.rotation * (Vector3)l.bearing,
						inverseDepth = l.inverseDepth,
						inverseDepthSigma = l.SharedInverseDepthSigma,
						node = wireNode?.Invoke(l.node) ?? 0,
						owner = l.owner,
					};
					l.hasWire = l.established && map.freezeEstablished;
				}

				data.landmarks.Add(l.wire);
				return l.ownerId;
			}

			if (l.TryPlace(map.Anchoring, out float3 origin, out float3 direction))
				data.landmarks.Add(new VisualMapData.Landmark
				{
					id = l.id,
					origin = toStorage(new Pose(origin, Quaternion.identity)).position,
					direction = toStorageRotation * (Vector3)direction,
					inverseDepth = l.inverseDepth,
					inverseDepthSigma = l.inverseDepthSigma,
				});
			return l.id;
		}

		// ---- writing -----------------------------------------------------------

		public static void Write(VisualMapData data, Stream stream)
		{
			using BinaryWriter w = new(stream, System.Text.Encoding.UTF8, true);
			w.Write(Magic);
			w.Write(Version);
			w.Write(data.frameId ?? "");
			w.Write(data.savedTicks);
			w.Write(data.vocabulary);
			w.Write(data.keyframes.Count);
			w.Write(data.landmarks.Count);

			// the probes first, so a reader ranking places stops after them
			w.Write(VisualVocabulary.BitsetLength);
			foreach (VisualMapData.Keyframe k in data.keyframes)
				for (int i = 0; i < VisualVocabulary.BitsetLength; i++)
					w.Write(k.probe != null ? k.probe[i] : 0ul);

			byte[] packedDescriptor = new byte[D];
			foreach (VisualMapData.Keyframe k in data.keyframes)
			{
				WritePose(w, k.camera);
				w.Write(k.intrinsics.fx);
				w.Write(k.intrinsics.fy);
				w.Write(k.intrinsics.cx);
				w.Write(k.intrinsics.cy);
				w.Write(k.timestampNs);
				w.Write(k.original);
				w.Write(k.node);
				w.Write(k.owner);
				w.Write(k.count);
				for (int i = 0; i < k.count; i++)
				{
					int row = k.Row(i);
					w.Write((ushort)math.clamp(math.round(k.keypoints[row].x * PixelScale), 0, ushort.MaxValue));
					w.Write((ushort)math.clamp(math.round(k.keypoints[row].y * PixelScale), 0, ushort.MaxValue));
					w.Write(((half)k.scores[row]).value);
					w.Write(k.landmarks[i]);
				}

				for (int i = 0; i < k.count; i++)
				{
					int row = k.Row(i) * D;
					for (int c = 0; c < D; c++)
						packedDescriptor[c] = (byte)(sbyte)math.clamp(math.round((float)k.descriptors[row + c] * 127f), -127, 127);
					w.Write(packedDescriptor);
				}
			}

			foreach (VisualMapData.Landmark l in data.landmarks)
			{
				w.Write(l.id);
				w.Write(l.origin.x);
				w.Write(l.origin.y);
				w.Write(l.origin.z);
				w.Write(l.direction.x);
				w.Write(l.direction.y);
				w.Write(l.direction.z);
				w.Write(l.inverseDepth);
				w.Write(l.inverseDepthSigma);
				w.Write(l.node);
				w.Write(l.owner);
			}

			w.Write(data.graph?.Length ?? 0);
			if (data.graph != null) w.Write(data.graph);
		}

		// ---- reading -----------------------------------------------------------

		/// <summary>The header and the probes alone: a few hundred KB at most, read to rank the map as a place.</summary>
		public static VisualMapHeader ReadHeader(Stream stream)
		{
			using BinaryReader r = new(stream, System.Text.Encoding.UTF8, true);
			return ReadHeader(r);
		}

		private static VisualMapHeader ReadHeader(BinaryReader r)
		{
			if (r.ReadUInt32() != Magic || r.ReadInt32() != Version) return null;
			VisualMapHeader h = new()
			{
				frameId = r.ReadString(),
				savedTicks = r.ReadInt64(),
				vocabulary = r.ReadUInt64(),
				keyframes = r.ReadInt32(),
				landmarks = r.ReadInt32(),
			};
			if (h.keyframes < 0 || h.landmarks < 0 || r.ReadInt32() != VisualVocabulary.BitsetLength) return null;
			long probeBytes = (long)h.keyframes * VisualVocabulary.BitsetLength * sizeof(ulong);
			if (r.BaseStream.CanSeek && probeBytes > r.BaseStream.Length - r.BaseStream.Position) return null;
			h.probes = new ulong[h.keyframes][];
			for (int k = 0; k < h.keyframes; k++)
			{
				ulong[] bits = new ulong[VisualVocabulary.BitsetLength];
				for (int i = 0; i < bits.Length; i++) bits[i] = r.ReadUInt64();
				h.probes[k] = bits;
			}

			return h;
		}

		/// <summary>The whole map; null when the file isn't one.</summary>
		public static VisualMapData Read(Stream stream)
		{
			using BinaryReader r = new(stream, System.Text.Encoding.UTF8, true);
			VisualMapHeader h = ReadHeader(r);
			if (h == null) return null;
			VisualMapData data = new() { frameId = h.frameId, savedTicks = h.savedTicks, vocabulary = h.vocabulary };
			for (int k = 0; k < h.keyframes; k++)
			{
				VisualMapData.Keyframe entry = new()
				{
					camera = ReadPose(r),
					intrinsics = new PinholeCamera(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
					timestampNs = r.ReadInt64(),
					original = r.ReadBoolean(),
					node = r.ReadUInt64(),
					owner = r.ReadUInt32(),
					probe = h.probes[k],
				};
				int count = r.ReadInt32();
				if (count < 0 || count > XFeatExtractor.MaxKeypoints) return null;
				entry.count = count;
				entry.keypoints = new float2[count];
				entry.scores = new float[count];
				entry.landmarks = new int[count];
				entry.descriptors = new half[count * D];
				for (int i = 0; i < count; i++)
				{
					entry.keypoints[i] = new float2(r.ReadUInt16(), r.ReadUInt16()) / PixelScale;
					entry.scores[i] = new half { value = r.ReadUInt16() };
					entry.landmarks[i] = r.ReadInt32();
				}

				// renormalized: the matchers were trained on unit descriptors
				float[] v = new float[D];
				for (int i = 0; i < count; i++)
				{
					float sum = 0;
					for (int c = 0; c < D; c++)
					{
						v[c] = r.ReadSByte() / 127f;
						sum += v[c] * v[c];
					}

					float inv = sum > 0 ? 1f / math.sqrt(sum) : 0;
					for (int c = 0; c < D; c++) entry.descriptors[i * D + c] = (half)(v[c] * inv);
				}

				data.keyframes.Add(entry);
			}

			for (int i = 0; i < h.landmarks; i++)
				data.landmarks.Add(new VisualMapData.Landmark
				{
					id = r.ReadInt32(),
					origin = new float3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
					direction = new float3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
					inverseDepth = r.ReadSingle(),
					inverseDepthSigma = r.ReadSingle(),
					node = r.ReadUInt64(),
					owner = r.ReadUInt32(),
				});

			int graphLength = r.ReadInt32();
			if (graphLength < 0 || stream.CanSeek && graphLength > stream.Length - stream.Position) return null;
			data.graph = r.ReadBytes(graphLength);
			return data.graph.Length == graphLength ? data : null;
		}

		private static void WritePose(BinaryWriter w, Pose pose)
		{
			w.Write(pose.position.x);
			w.Write(pose.position.y);
			w.Write(pose.position.z);
			w.Write(pose.rotation.x);
			w.Write(pose.rotation.y);
			w.Write(pose.rotation.z);
			w.Write(pose.rotation.w);
		}

		private static Pose ReadPose(BinaryReader r) =>
			new(new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()),
				new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
	}
}
