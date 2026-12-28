using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.LaserTag.Walls
{
	/// <summary>Meshes for walls and the cylinders at their nodes, in world space. UVs are in meters, so textures keep their scale on every wall.</summary>
	public static class WallMesh
	{
		/// <summary>How far a mitred corner may reach from its node, in half thicknesses. Sharper corners are cut short.</summary>
		public const float MaxMiter = 4f;

		/// <summary>
		/// Where a wall's sides end at one of its nodes. Left and right are offsets from the node as seen looking away
		/// from it along the wall.
		/// </summary>
		public struct End
		{
			public Vector3 node;
			public Vector3 left;
			public Vector3 right;
			/// <summary>The end is closed with a face, since not every side of it is covered by a wall as tall.</summary>
			public bool closed;
			/// <summary>Three or more walls meet here; the wall's top reaches to the node so the hub between them is covered.</summary>
			public bool pointed;

			/// <summary>The square end of a wall no other meets.</summary>
			public static End Free(Vector3 node, Vector3 away, float halfThickness)
			{
				Vector3 left = Left(Flat(away)) * halfThickness;
				return new End { node = node, left = left, right = -left, closed = true };
			}
		}

		/// <summary>
		/// The corner where the left side of the wall leaving along <paramref name="away"/> meets the right side of the
		/// next wall counterclockwise (seen from above), as an offset from their node.
		/// </summary>
		public static Vector3 Miter(Vector3 away, Vector3 nextCounterclockwise, float halfThickness)
		{
			Vector3 awayLeft = Left(Flat(away));
			Vector3 nextRight = -Left(Flat(nextCounterclockwise));
			float dot = Vector3.Dot(awayLeft, nextRight);
			if (1 + dot < 1e-3f) return awayLeft * halfThickness;
			Vector3 corner = (awayLeft + nextRight) / (1 + dot) * halfThickness;
			return Vector3.ClampMagnitude(corner, MaxMiter * halfThickness);
		}

		/// <summary>A wall <paramref name="thickness"/> thick from <paramref name="a"/> to <paramref name="b"/> with square ends, rising <paramref name="height"/> above each.</summary>
		public static void Wall(Mesh mesh, Vector3 a, Vector3 b, float height, float thickness)
		{
			Vector3 along = AlongOrForward(a, b);
			Wall(mesh, End.Free(a, along, thickness / 2), End.Free(b, -along, thickness / 2), height);
		}

		/// <summary>A wall from <paramref name="a"/> to <paramref name="b"/>, rising <paramref name="height"/> above each.</summary>
		public static void Wall(Mesh mesh, End a, End b, float height)
		{
			Begin();
			Vector3 along = AlongOrForward(a.node, b.node);
			Vector3 up = Vector3.up * height;

			// left and right here are as seen looking from a toward b
			Vector3 aLeft = a.node + a.left, aRight = a.node + a.right;
			Vector3 bLeft = b.node + b.right, bRight = b.node + b.left;
			Vector3 aLeftTop = aLeft + up, aRightTop = aRight + up, bLeftTop = bLeft + up, bRightTop = bRight + up;

			UvFrame(aRight, Flat(bRight - aRight), Vector3.up);
			Quad(aRightTop, bRightTop, bRight, aRight);
			UvFrame(bLeft, Flat(aLeft - bLeft), Vector3.up);
			Quad(bLeftTop, aLeftTop, aLeft, bLeft);

			bool aPointed = a.pointed && Clockwise(aRight, a.node, aLeft);
			bool bPointed = b.pointed && Clockwise(bLeft, b.node, bRight);
			if (a.closed) EndFace(aLeft, a.node, aRight, aPointed, up);
			if (b.closed) EndFace(bRight, b.node, bLeft, bPointed, up);

			UvFrame(a.node + up, along, Left(along));
			Quad(aLeftTop, bLeftTop, bRightTop, aRightTop);
			if (aPointed) Triangle(aRightTop, a.node + up, aLeftTop);
			if (bPointed) Triangle(bLeftTop, b.node + up, bRightTop);

			UvFrame(a.node, along, -Left(along));
			Quad(aRight, bRight, bLeft, aLeft);
			if (aPointed) Triangle(aLeft, a.node, aRight);
			if (bPointed) Triangle(bRight, b.node, bLeft);

			Finish(mesh);
		}

		// left and right are as seen facing the end from outside
		private static void EndFace(Vector3 left, Vector3 tip, Vector3 right, bool pointed, Vector3 up)
		{
			if (pointed)
			{
				UprightFace(left, tip, up);
				UprightFace(tip, right, up);
			}
			else UprightFace(left, right, up);
		}

		private static void UprightFace(Vector3 left, Vector3 right, Vector3 up)
		{
			UvFrame(left, Flat(right - left), Vector3.up);
			Quad(left + up, right + up, right, left);
		}

		/// <summary>An upright cylinder standing on <paramref name="foot"/>.</summary>
		public static void Cylinder(Mesh mesh, Vector3 foot, float height, float diameter)
		{
			const int sides = 20;
			Begin();
			Vector3 up = Vector3.up * height;
			Vector3 previous = foot + Vector3.right * (diameter / 2);
			for (int i = 1; i <= sides; i++)
			{
				float angle = i * 2 * Mathf.PI / sides;
				Vector3 next = foot + new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle)) * (diameter / 2);
				UvFrame(previous, Flat(next - previous), Vector3.up);
				Quad(previous + up, next + up, next, previous);
				UvFrame(foot, Vector3.right, Vector3.forward);
				Triangle(foot + up, next + up, previous + up);
				Triangle(foot, previous, next);
				previous = next;
			}
			Finish(mesh);
		}

		// ------- building ---------------------------------------------

		private static readonly List<Vector3> vertices = new();
		private static readonly List<Vector2> uvs = new();
		private static readonly List<int> triangles = new();
		private static Vector3 uvOrigin, uvU, uvV;

		private static Vector3 Flat(Vector3 direction)
		{
			direction.y = 0;
			return direction.sqrMagnitude > 1e-8f ? direction.normalized : Vector3.zero;
		}

		private static Vector3 AlongOrForward(Vector3 a, Vector3 b)
		{
			Vector3 along = Flat(b - a);
			return along == Vector3.zero ? Vector3.forward : along;
		}

		// counterclockwise of a flat direction, seen from above
		private static Vector3 Left(Vector3 direction) => new(-direction.z, 0, direction.x);

		// seen from above
		private static bool Clockwise(Vector3 p0, Vector3 p1, Vector3 p2) =>
			(p1.x - p0.x) * (p2.z - p0.z) - (p1.z - p0.z) * (p2.x - p0.x) < -1e-8f;

		private static void Begin()
		{
			vertices.Clear();
			uvs.Clear();
			triangles.Clear();
		}

		private static void Finish(Mesh mesh)
		{
			mesh.Clear();
			mesh.SetVertices(vertices);
			mesh.SetUVs(0, uvs);
			mesh.SetTriangles(triangles, 0);
			mesh.RecalculateNormals();
			mesh.RecalculateTangents();
			mesh.RecalculateBounds();
		}

		private static void UvFrame(Vector3 origin, Vector3 u, Vector3 v)
		{
			uvOrigin = origin;
			uvU = u;
			uvV = v;
		}

		private static void Vertex(Vector3 position)
		{
			vertices.Add(position);
			Vector3 offset = position - uvOrigin;
			uvs.Add(new Vector2(Vector3.Dot(offset, uvU), Vector3.Dot(offset, uvV)));
		}

		// faces wind clockwise seen from outside, which Unity draws as front faces
		private static void Quad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
		{
			int first = vertices.Count;
			Vertex(p0);
			Vertex(p1);
			Vertex(p2);
			Vertex(p3);
			triangles.Add(first);
			triangles.Add(first + 1);
			triangles.Add(first + 2);
			triangles.Add(first);
			triangles.Add(first + 2);
			triangles.Add(first + 3);
		}

		private static void Triangle(Vector3 p0, Vector3 p1, Vector3 p2)
		{
			int first = vertices.Count;
			Vertex(p0);
			Vertex(p1);
			Vertex(p2);
			triangles.Add(first);
			triangles.Add(first + 1);
			triangles.Add(first + 2);
		}
	}
}
