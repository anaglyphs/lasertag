using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace Anaglyph.XR
{
	/// <summary>Flattens the triangle geometry of an OpenXR controller GLB into Unity grip space.</summary>
	internal sealed class ControllerGeometry
	{
		private const int MaxVertices = 500_000;
		private readonly List<Vector3> vertices = new();
		private readonly List<int> triangles = new();

		public Mesh CreateMesh()
		{
			Mesh mesh = new()
			{
				name = "OpenXR controller",
				indexFormat = vertices.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16
			};
			mesh.SetVertices(vertices);
			mesh.SetTriangles(triangles, 0);
			mesh.UploadMeshData(true);
			return mesh;
		}

		public static ControllerGeometry Decode(byte[] bytes)
		{
			if (bytes.Length < 28 || BitConverter.ToUInt32(bytes, 0) != 0x46546C67 ||
			    BitConverter.ToUInt32(bytes, 4) != 2 || BitConverter.ToUInt32(bytes, 8) != bytes.Length ||
			    BitConverter.ToUInt32(bytes, 16) != 0x4E4F534A) return null;

			int jsonLength = BitConverter.ToInt32(bytes, 12);
			if (jsonLength <= 0 || jsonLength > bytes.Length - 28) return null;
			int binary = 28 + jsonLength;
			if (BitConverter.ToUInt32(bytes, binary - 4) != 0x004E4942 ||
			    BitConverter.ToUInt32(bytes, binary - 8) > bytes.Length - binary) return null;

			Document document;
			try
			{
				document = JsonUtility.FromJson<Document>(Encoding.UTF8.GetString(bytes, 20, jsonLength));
			}
			catch (ArgumentException)
			{
				return null;
			}

			if (document?.scenes == null || !TryGet(document.scenes, document.scene, out Scene scene) ||
			    scene.nodes == null || document.nodes == null) return null;

			ControllerGeometry geometry = new();
			bool[] visited = new bool[document.nodes.Length];
			foreach (int root in scene.nodes)
				if (!ReadNode(root, Matrix4x4.identity, 0)) return null;
			return geometry.triangles.Count > 0 ? geometry : null;

			bool ReadNode(int index, Matrix4x4 parent, int depth)
			{
				if (depth > 64 || !TryGet(document.nodes, index, out Node node) || visited[index]) return false;
				visited[index] = true;
				Matrix4x4 transform = parent * node.LocalTransform();
				if (node.mesh >= 0)
				{
					if (!TryGet(document.meshes, node.mesh, out Model model) || model.primitives == null) return false;
					foreach (Primitive primitive in model.primitives)
					{
						if (primitive == null) return false;
						if (primitive.mode != 4) continue;
						if (!geometry.AddTriangles(document, bytes, binary, primitive, transform)) return false;
					}
				}

				if (node.children != null)
					foreach (int child in node.children)
						if (!ReadNode(child, transform, depth + 1)) return false;
				return true;
			}
		}

		private bool AddTriangles(Document document, byte[] bytes, int binary, Primitive primitive, Matrix4x4 transform)
		{
			if (primitive.attributes == null ||
			    !TryGet(document.accessors, primitive.attributes.POSITION, out Accessor positions) ||
			    positions.type != "VEC3" || positions.componentType != 5126 ||
			    positions.count > MaxVertices - vertices.Count ||
			    !positions.TryRange(document, bytes, binary, 12, out int start, out int stride)) return false;

			int first = vertices.Count;
			for (int i = 0; i < positions.count; i++)
			{
				int offset = start + i * stride;
				Vector3 point = transform.MultiplyPoint3x4(new Vector3(BitConverter.ToSingle(bytes, offset),
					BitConverter.ToSingle(bytes, offset + 4), BitConverter.ToSingle(bytes, offset + 8)));
				if (!float.IsFinite(point.sqrMagnitude)) return false;
				vertices.Add(new Vector3(point.x, point.y, -point.z));
			}

			int count = positions.count;
			int width = 0;
			if (primitive.indices >= 0)
			{
				if (!TryGet(document.accessors, primitive.indices, out Accessor indices) || indices.type != "SCALAR") return false;
				width = indices.componentType switch { 5121 => 1, 5123 => 2, 5125 => 4, _ => 0 };
				if (width == 0 || !indices.TryRange(document, bytes, binary, width, out start, out stride)) return false;
				count = indices.count;
			}

			if (count % 3 != 0 || count > MaxVertices * 6 - triangles.Count) return false;
			// The Z reflection reverses winding unless a mirrored glTF node already reversed it.
			bool reverse = transform.determinant >= 0;
			for (int i = 0; i < count; i += 3)
			{
				int a = Index(i);
				int b = Index(i + 1);
				int c = Index(i + 2);
				if ((uint)a >= positions.count || (uint)b >= positions.count || (uint)c >= positions.count) return false;
				triangles.Add(first + a);
				triangles.Add(first + (reverse ? c : b));
				triangles.Add(first + (reverse ? b : c));
			}
			return true;

			int Index(int i)
			{
				int offset = start + i * stride;
				return width switch
				{
					1 => bytes[offset],
					2 => BitConverter.ToUInt16(bytes, offset),
					4 => BitConverter.ToInt32(bytes, offset),
					_ => i
				};
			}
		}

		private static bool TryGet<T>(T[] items, int index, out T item) where T : class
		{
			item = items != null && (uint)index < items.Length ? items[index] : null;
			return item != null;
		}

		[Serializable] private sealed class Document
		{
			public int scene;
			public Scene[] scenes;
			public Node[] nodes;
			public Model[] meshes;
			public Accessor[] accessors;
			public BufferView[] bufferViews;
		}

		[Serializable] private sealed class Scene { public int[] nodes; }
		[Serializable] private sealed class Model { public Primitive[] primitives; }
		[Serializable] private sealed class Attributes { public int POSITION = -1; }

		[Serializable] private sealed class Primitive
		{
			public int mode = 4;
			public int indices = -1;
			public Attributes attributes;
		}

		[Serializable] private sealed class Node
		{
			public int mesh = -1;
			public int[] children;
			public float[] matrix, translation, rotation, scale;

			public Matrix4x4 LocalTransform()
			{
				if (matrix is { Length: 16 })
				{
					Matrix4x4 result = default;
					for (int i = 0; i < 16; i++) result[i] = matrix[i];
					return result;
				}
				Vector3 position = translation is { Length: 3 } ? new Vector3(translation[0], translation[1], translation[2]) : Vector3.zero;
				Quaternion orientation = rotation is { Length: 4 } ? new Quaternion(rotation[0], rotation[1], rotation[2], rotation[3]) : Quaternion.identity;
				Vector3 size = scale is { Length: 3 } ? new Vector3(scale[0], scale[1], scale[2]) : Vector3.one;
				return Matrix4x4.TRS(position, orientation, size);
			}
		}

		[Serializable] private sealed class BufferView
		{
			public int buffer, byteOffset, byteLength, byteStride;
		}

		[Serializable] private sealed class Accessor
		{
			public int bufferView = -1;
			public int byteOffset, count, componentType;
			public string type;

			public bool TryRange(Document document, byte[] bytes, int binary, int width, out int start, out int stride)
			{
				start = stride = 0;
				if (!TryGet(document.bufferViews, bufferView, out BufferView view) || view.buffer != 0 ||
				    view.byteOffset < 0 || view.byteLength < 0 || byteOffset < 0 || count <= 0 ||
				    (long)binary + view.byteOffset + view.byteLength > bytes.Length) return false;
				stride = view.byteStride == 0 ? width : view.byteStride;
				if (stride < width || byteOffset + (long)(count - 1) * stride + width > view.byteLength) return false;
				start = binary + view.byteOffset + byteOffset;
				return true;
			}
		}
	}
}
