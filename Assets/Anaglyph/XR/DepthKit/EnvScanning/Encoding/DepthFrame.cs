using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.XR.DepthKit.EnvScanning.Encoding
{
	/// <summary>
	/// Everything a receiver needs to integrate one depth frame besides its pixels:
	/// the camera pose and the projection as view-angle tangents (the XrFovf
	/// convention), so frames from a headset with different optics still land where
	/// they were seen, and the distances and surface angles the sender's sensor is trusted
	/// at. Rows run bottom to top. Pixels are linear depth codes of <see cref="codeBits"/> bits,
	/// 0 = invalid, row-major; codes wider than 8 bits travel in 16-bit containers,
	/// whose top bit (0x8000) flags a mask pixel: the depth is a player's silhouette,
	/// and receivers carve free space in front of it without writing a surface.
	/// </summary>
	[StructLayout(LayoutKind.Sequential)]
	public struct DepthFrameHeader
	{
		public const byte CurrentVersion = 2;

		public byte version;
		public byte compression; // DepthFrameCompression

		/// <summary>
		/// Bits per depth code: 8 or 12. Codes span zRange linearly, so the step is
		/// (zMax-zMin)/(2^bits-2): 21.6mm at 8 bits over 0.5–6m (visible banding), 1.3mm at 12.
		/// </summary>
		public byte codeBits;
		public byte reserved0;
		public ushort width;
		public ushort height;
		/// <summary>
		/// How many sensor frames this one stands for. The sender integrates every frame
		/// it captures but only broadcasts some; the ones it held back are folded into the
		/// next sent frame's weight so peers' voxels move and settle as far as the sender's did.
		/// </summary>
		public ushort weight;
		public ushort reserved1;

		/// <summary>World-space camera pose. The view convention is GL: camera looks down -Z.</summary>
		public float3 position;
		public quaternion rotation;

		/// <summary>Tangents of the left, right, bottom and top view angles (left and bottom negative).</summary>
		public float4 tangents;

		/// <summary>Linear depth spanned by code 1..max, uniformly.</summary>
		public float2 zRange;

		/// <summary>Nearest and farthest a voxel may be from the eye, meters, to integrate from this frame.</summary>
		public float2 eyeDistanceRange;

		/// <summary>Least dot product between the view ray and the surface normal to integrate from this frame.</summary>
		public float minSurfaceDot;

		public int PixelCount => width * height;

		/// <summary>Bytes per code in the packed buffer: 1 for 8-bit codes, 2 otherwise.</summary>
		public int CodeBytes => codeBits <= 8 ? 1 : 2;

		/// <summary>Length of the packed code buffer for these dimensions.</summary>
		public int PackedBytes => PixelCount * CodeBytes;

		public bool IsSane =>
			version == CurrentVersion &&
			(codeBits == 8 || codeBits == 12) &&
			weight >= 1 &&
			width >= 4 && height >= 1 && width % 4 == 0 &&
			width <= 1024 && height <= 1024 &&
			zRange.x > 0 && zRange.y > zRange.x && math.isfinite(zRange.y) &&
			eyeDistanceRange.x >= 0 && eyeDistanceRange.y > eyeDistanceRange.x && math.isfinite(eyeDistanceRange.y) &&
			minSurfaceDot >= -1 && minSurfaceDot <= 1 &&
			tangents.y > tangents.x && tangents.w > tangents.z &&
			math.all(math.isfinite(position)) && math.abs(math.lengthsq(rotation.value) - 1f) < 0.01f &&
			math.all(math.isfinite(tangents));

		// mirrors DepthKitDriver: a GL-style view matrix is a Unity TRS with Z flipped
		private static readonly Vector3 GLScale = new(1, 1, -1);

		public Matrix4x4 ViewInverse => Matrix4x4.TRS(position, rotation, GLScale);
		public Matrix4x4 View => ViewInverse.inverse;

		public static void PoseFromViewInverse(Matrix4x4 viewInverse, out float3 position, out quaternion rotation)
		{
			position = (Vector3)viewInverse.GetColumn(3);
			// columns are R.x, R.y, -R.z of the camera rotation
			Vector3 forward = -(Vector3)viewInverse.GetColumn(2);
			Vector3 up = viewInverse.GetColumn(1);
			rotation = Quaternion.LookRotation(forward, up);
		}

		/// <summary>Tangents of an off-center GL projection matrix's frustum edges.</summary>
		public static float4 TangentsFromProjection(Matrix4x4 p)
		{
			float x = p.m00, a = p.m02, y = p.m11, b = p.m12;
			return new float4((a - 1f) / x, (a + 1f) / x, (b - 1f) / y, (b + 1f) / y);
		}
	}

	public enum DepthFrameCompression : byte
	{
		Raw = 0,

		// each code predicted from its left neighbor (first column: from above), the
		// residuals deflated. depth is smooth, so residuals cluster near zero
		PredictedDeflate = 1
	}

	/// <summary>
	/// Wire format of a depth frame: <see cref="DepthFrameHeader"/> followed by the
	/// (possibly compressed) codes. Each call owns its buffers so sends and receives can overlap.
	/// </summary>
	public static class DepthFrameCodec
	{
		public static readonly int HeaderSize = UnsafeUtility.SizeOf<DepthFrameHeader>();

		public static void Encode(DepthFrameHeader header, NativeArray<byte> codes, DepthFrameCompression compression, MemoryStream output) =>
			Encode(header, codes.AsReadOnlySpan(), compression, output);

		/// <summary>Writes a frame at the stream's current position, after any transport header.</summary>
		public static void Encode(DepthFrameHeader header, ReadOnlySpan<byte> codes, DepthFrameCompression compression, MemoryStream output)
		{
			if (codes.Length != header.PackedBytes)
				throw new ArgumentException("code buffer does not match the header's dimensions and code width");
			if (compression != DepthFrameCompression.Raw && compression != DepthFrameCompression.PredictedDeflate)
				throw new ArgumentOutOfRangeException(nameof(compression));

			header.version = DepthFrameHeader.CurrentVersion;
			header.compression = (byte)compression;
			Span<byte> headerBytes = stackalloc byte[HeaderSize];
			MemoryMarshal.Write(headerBytes, ref header);
			output.Write(headerBytes);

			if (compression == DepthFrameCompression.Raw)
			{
				output.Write(codes);
				return;
			}

			byte[] residuals = ArrayPool<byte>.Shared.Rent(codes.Length);
			try
			{
				if (header.CodeBytes == 1) Predict8(codes, header.width, residuals);
				else Predict16(MemoryMarshal.Cast<byte, ushort>(codes), header.width, residuals);
				using DeflateStream deflate = new(output, System.IO.Compression.CompressionLevel.Fastest, true);
				deflate.Write(residuals, 0, codes.Length);
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(residuals);
			}
		}

		/// <summary>
		/// Reads the header alone so a receiver can size its buffer and reject frames before decoding.
		/// </summary>
		public static bool TryReadHeader(ArraySegment<byte> wire, int offset, out DepthFrameHeader header)
		{
			header = default;
			if (wire.Array == null || offset < 0 || offset > wire.Count - HeaderSize) return false;
			header = MemoryMarshal.Read<DepthFrameHeader>(wire.Array.AsSpan(wire.Offset + offset, HeaderSize));
			return header.IsSane;
		}

		public static bool Decode(ArraySegment<byte> wire, int offset, in DepthFrameHeader header, NativeArray<byte> codes) =>
			Decode(wire, offset, header, codes.AsSpan());

		public static bool Decode(ArraySegment<byte> wire, int offset, in DepthFrameHeader header, Span<byte> codes)
		{
			if (codes.Length != header.PackedBytes || offset < 0 || offset > wire.Count - HeaderSize) return false;

			int bodyOffset = offset + HeaderSize;
			if ((DepthFrameCompression)header.compression == DepthFrameCompression.Raw)
			{
				if (wire.Count - bodyOffset != codes.Length) return false;
				wire.Array.AsSpan(wire.Offset + bodyOffset, codes.Length).CopyTo(codes);
				return true;
			}

			if ((DepthFrameCompression)header.compression != DepthFrameCompression.PredictedDeflate) return false;
			byte[] residuals = ArrayPool<byte>.Shared.Rent(codes.Length);
			try
			{
				if (!TryInflate(wire, bodyOffset, residuals, codes.Length, out int length) || length != codes.Length) return false;
				if (header.CodeBytes == 1) Unpredict8(residuals, header.width, codes);
				else Unpredict16(residuals, header.width, MemoryMarshal.Cast<byte, ushort>(codes));
				return true;
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(residuals);
			}
		}

		/// <summary>Deflates <paramref name="source"/> into <paramref name="output"/> at its position.</summary>
		public static void Deflate(NativeArray<byte> source, MemoryStream output)
		{
			using DeflateStream deflate = new(output, System.IO.Compression.CompressionLevel.Fastest, true);
			deflate.Write(source.AsReadOnlySpan());
		}

		public static bool TryInflate(ArraySegment<byte> source, int offset, NativeArray<byte> output, out int length)
		{
			byte[] bytes = ArrayPool<byte>.Shared.Rent(output.Length);
			try
			{
				if (!TryInflate(source, offset, bytes, output.Length, out length)) return false;
				NativeArray<byte>.Copy(bytes, 0, output, 0, length);
				return true;
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(bytes);
			}
		}

		public static bool TryInflate(ArraySegment<byte> source, int offset, byte[] output, int capacity, out int length)
		{
			length = 0;
			if (offset < 0 || offset > source.Count || capacity < 0 || capacity > output.Length) return false;
			try
			{
				using MemoryStream input = new(source.Array, source.Offset + offset, source.Count - offset, false);
				using DeflateStream inflate = new(input, CompressionMode.Decompress);
				int read;
				while (length < capacity && (read = inflate.Read(output, length, capacity - length)) > 0)
					length += read;

				// A pooled buffer may have extra space. The wire limit is the requested capacity.
				if (length < capacity) return true;
				return capacity > 0 ? inflate.Read(output, 0, 1) == 0 : inflate.ReadByte() == -1;
			}
			catch (Exception corrupt) when (corrupt is InvalidDataException or IOException)
			{
				return false;
			}
		}

		private static void Predict8(ReadOnlySpan<byte> codes, int width, byte[] residuals)
		{
			for (int row = 0; row < codes.Length; row += width)
			{
				byte prediction = row == 0 ? (byte)0 : codes[row - width];
				for (int i = row; i < row + width; i++)
				{
					byte value = codes[i];
					residuals[i] = unchecked((byte)(value - prediction));
					prediction = value;
				}
			}
		}

		private static void Unpredict8(byte[] residuals, int width, Span<byte> codes)
		{
			for (int row = 0; row < codes.Length; row += width)
			{
				byte prediction = row == 0 ? (byte)0 : codes[row - width];
				for (int i = row; i < row + width; i++)
				{
					prediction = unchecked((byte)(residuals[i] + prediction));
					codes[i] = prediction;
				}
			}
		}

		// Separate low and high bytes so Deflate sees the nearly constant high bytes together.
		private static void Predict16(ReadOnlySpan<ushort> values, int width, byte[] residuals)
		{
			for (int row = 0; row < values.Length; row += width)
			{
				ushort prediction = row == 0 ? (ushort)0 : values[row - width];
				for (int i = row; i < row + width; i++)
				{
					ushort value = values[i];
					ushort residual = unchecked((ushort)(value - prediction));
					residuals[i] = (byte)(residual & 0xFF);
					residuals[values.Length + i] = (byte)(residual >> 8);
					prediction = value;
				}
			}
		}

		private static void Unpredict16(byte[] residuals, int width, Span<ushort> values)
		{
			for (int row = 0; row < values.Length; row += width)
			{
				ushort prediction = row == 0 ? (ushort)0 : values[row - width];
				for (int i = row; i < row + width; i++)
				{
					int residual = residuals[i] | (residuals[values.Length + i] << 8);
					prediction = unchecked((ushort)(residual + prediction));
					values[i] = prediction;
				}
			}
		}
	}
}
