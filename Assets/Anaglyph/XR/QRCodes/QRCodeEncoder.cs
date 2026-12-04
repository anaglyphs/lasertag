using System;
using System.Text;
using UnityEngine;

namespace Anaglyph.XR.QRCodes
{
	/// <summary>
	/// Spec-compliant ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level M, Versions 1–10).
	/// Generates a crisp <see cref="Texture2D"/> with no external library dependencies.
	/// </summary>
	public static class QRCodeEncoder
	{
		private const int EccLevelMFormatBits = 0b00; // L=01, M=00, Q=11, H=10
		private const int FormatMask = 0x5412;

		private readonly struct VersionSpec
		{
			public readonly int version;
			public readonly int dataCodewords;
			public readonly int ecCodewordsPerBlock;
			public readonly int group1Blocks;
			public readonly int group1DataCodewords;
			public readonly int group2Blocks;
			public readonly int group2DataCodewords;

			public VersionSpec(int version, int dataCodewords, int ecCodewordsPerBlock,
				int group1Blocks, int group1DataCodewords, int group2Blocks = 0, int group2DataCodewords = 0)
			{
				this.version = version;
				this.dataCodewords = dataCodewords;
				this.ecCodewordsPerBlock = ecCodewordsPerBlock;
				this.group1Blocks = group1Blocks;
				this.group1DataCodewords = group1DataCodewords;
				this.group2Blocks = group2Blocks;
				this.group2DataCodewords = group2DataCodewords;
			}

			public int Size => 17 + 4 * version;
			public int CountBits => version <= 9 ? 8 : 16;
		}

		// ISO/IEC 18004 Table 9 — Error Correction Level M, Versions 1..10
		private static readonly VersionSpec[] Specs =
		{
			new(1, 16, 10, 1, 16),
			new(2, 28, 16, 1, 28),
			new(3, 44, 26, 1, 44),
			new(4, 64, 18, 2, 32),
			new(5, 86, 24, 2, 43),
			new(6, 108, 16, 4, 27),
			new(7, 124, 18, 4, 31),
			new(8, 154, 22, 2, 38, 2, 39),
			new(9, 182, 22, 3, 36, 2, 37),
			new(10, 216, 26, 4, 43, 1, 44),
		};

		internal static readonly int[][] AlignmentCoords =
		{
			Array.Empty<int>(), // v1
			new[] { 6, 18 },
			new[] { 6, 22 },
			new[] { 6, 26 },
			new[] { 6, 30 },
			new[] { 6, 34 },
			new[] { 6, 22, 38 },
			new[] { 6, 24, 42 },
			new[] { 6, 26, 46 },
			new[] { 6, 28, 50 },
		};

		/// <summary>Encodes <paramref name="text"/> as a boolean module grid (true = dark module, row-major top-to-bottom).</summary>
		public static bool[,] Encode(string text)
		{
			if (string.IsNullOrEmpty(text))
				throw new ArgumentException("QR payload must not be empty.", nameof(text));

			byte[] payload = Encoding.UTF8.GetBytes(text);
			VersionSpec spec = SelectVersion(payload.Length);

			byte[] dataCodewords = BuildDataCodewords(payload, spec);
			byte[] finalCodewords = InterleaveWithEcc(dataCodewords, spec);

			int size = spec.Size;
			bool[,] modules = new bool[size, size];
			bool[,] isFunction = new bool[size, size];

			DrawFunctionPatterns(modules, isFunction, spec.version);
			DrawCodewords(modules, isFunction, finalCodewords);

			int bestMask = SelectBestMask(modules, isFunction, spec.version);
			ApplyMask(modules, isFunction, bestMask);
			DrawFormatBits(modules, isFunction, bestMask);
			if (spec.version >= 7)
				DrawVersionBits(modules, isFunction, spec.version);

			return modules;
		}

		/// <summary>Creates a crisp point-filtered <see cref="Texture2D"/> for <paramref name="text"/>.</summary>
		public static Texture2D CreateTexture(string text, int pixelsPerModule = 16, int quietZoneModules = 4)
		{
			bool[,] modules = Encode(text);
			int moduleSize = modules.GetLength(0);
			int totalModules = moduleSize + quietZoneModules * 2;
			int texSize = totalModules * pixelsPerModule;

			Color32 white = new(255, 255, 255, 255);
			Color32 black = new(0, 0, 0, 255);
			Color32[] pixels = new Color32[texSize * texSize];
			Array.Fill(pixels, white);

			for (int my = 0; my < moduleSize; my++)
			{
				// Texture2D y=0 is bottom, QR row 0 is top.
				int destModuleY = totalModules - 1 - (my + quietZoneModules);
				int startY = destModuleY * pixelsPerModule;

				for (int mx = 0; mx < moduleSize; mx++)
				{
					if (!modules[my, mx]) continue;
					int startX = (mx + quietZoneModules) * pixelsPerModule;
					for (int py = 0; py < pixelsPerModule; py++)
					{
						int rowOffset = (startY + py) * texSize + startX;
						for (int px = 0; px < pixelsPerModule; px++)
							pixels[rowOffset + px] = black;
					}
				}
			}

			Texture2D texture = new(texSize, texSize, TextureFormat.RGBA32, false)
			{
				filterMode = FilterMode.Point,
				wrapMode = TextureWrapMode.Clamp,
				name = "OperatorQRCode"
			};
			texture.SetPixels32(pixels);
			texture.Apply(false, false);
			return texture;
		}

		private static VersionSpec SelectVersion(int byteCount)
		{
			foreach (VersionSpec spec in Specs)
			{
				int headerBits = 4 + spec.CountBits;
				int requiredBits = headerBits + byteCount * 8;
				if (requiredBits <= spec.dataCodewords * 8)
					return spec;
			}

			throw new ArgumentException($"QR payload too long ({byteCount} bytes; max supported is 213 bytes).");
		}

		private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
		{
			int capacityBits = spec.dataCodewords * 8;
			BitWriter bits = new(capacityBits);

			// Byte mode indicator: 0100
			bits.Append(0b0100, 4);
			bits.Append(payload.Length, spec.CountBits);
			foreach (byte b in payload)
				bits.Append(b, 8);

			// Terminator (up to 4 zero bits)
			int terminator = Math.Min(4, capacityBits - bits.BitLength);
			bits.Append(0, terminator);

			// Pad to byte boundary
			int rem = bits.BitLength % 8;
			if (rem != 0)
				bits.Append(0, 8 - rem);

			// Alternating pad bytes 0xEC, 0x11
			byte[] data = bits.ToByteArray(spec.dataCodewords);
			int filledBytes = bits.BitLength / 8;
			for (int i = filledBytes, pad = 0; i < spec.dataCodewords; i++, pad++)
				data[i] = (pad & 1) == 0 ? (byte)0xEC : (byte)0x11;

			return data;
		}

		private static byte[] InterleaveWithEcc(byte[] data, VersionSpec spec)
		{
			int totalBlocks = spec.group1Blocks + spec.group2Blocks;
			byte[][] dataBlocks = new byte[totalBlocks][];
			byte[][] ecBlocks = new byte[totalBlocks][];

			int offset = 0;
			int blockIndex = 0;
			int maxDataLen = 0;

			for (int i = 0; i < spec.group1Blocks; i++)
			{
				byte[] block = new byte[spec.group1DataCodewords];
				Array.Copy(data, offset, block, 0, block.Length);
				offset += block.Length;
				dataBlocks[blockIndex] = block;
				ecBlocks[blockIndex] = ReedSolomonCompute(block, spec.ecCodewordsPerBlock);
				maxDataLen = Math.Max(maxDataLen, block.Length);
				blockIndex++;
			}

			for (int i = 0; i < spec.group2Blocks; i++)
			{
				byte[] block = new byte[spec.group2DataCodewords];
				Array.Copy(data, offset, block, 0, block.Length);
				offset += block.Length;
				dataBlocks[blockIndex] = block;
				ecBlocks[blockIndex] = ReedSolomonCompute(block, spec.ecCodewordsPerBlock);
				maxDataLen = Math.Max(maxDataLen, block.Length);
				blockIndex++;
			}

			byte[] result = new byte[spec.dataCodewords + totalBlocks * spec.ecCodewordsPerBlock];
			int outPos = 0;

			for (int col = 0; col < maxDataLen; col++)
			{
				for (int b = 0; b < totalBlocks; b++)
				{
					if (col < dataBlocks[b].Length)
						result[outPos++] = dataBlocks[b][col];
				}
			}

			for (int col = 0; col < spec.ecCodewordsPerBlock; col++)
			{
				for (int b = 0; b < totalBlocks; b++)
					result[outPos++] = ecBlocks[b][col];
			}

			return result;
		}

		private static byte[] ReedSolomonCompute(byte[] data, int degree)
		{
			byte[] divisor = ReedSolomonGenerator(degree);
			byte[] remainder = new byte[degree];

			foreach (byte b in data)
			{
				byte factor = (byte)(b ^ remainder[0]);
				Array.Copy(remainder, 1, remainder, 0, degree - 1);
				remainder[degree - 1] = 0;
				for (int i = 0; i < degree; i++)
					remainder[i] ^= GfMultiply(divisor[i], factor);
			}

			return remainder;
		}

		private static byte[] ReedSolomonGenerator(int degree)
		{
			byte[] poly = new byte[degree];
			poly[degree - 1] = 1;
			byte root = 1;
			for (int i = 0; i < degree; i++)
			{
				for (int j = 0; j < degree; j++)
				{
					poly[j] = GfMultiply(poly[j], root);
					if (j + 1 < degree)
						poly[j] ^= poly[j + 1];
				}

				root = GfMultiply(root, 0x02);
			}

			return poly;
		}

		internal static byte GfMultiply(byte x, byte y)
		{
			int z = 0;
			for (int i = 7; i >= 0; i--)
			{
				z = (z << 1) ^ ((z >> 7) * 0x11D);
				z ^= ((y >> i) & 1) * x;
			}

			return (byte)z;
		}

		private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version)
		{
			int size = modules.GetLength(0);

			// Timing patterns
			for (int i = 0; i < size; i++)
			{
				SetFunctionModule(modules, isFunction, 6, i, (i & 1) == 0);
				SetFunctionModule(modules, isFunction, i, 6, (i & 1) == 0);
			}

			// 3 Finder patterns + separators
			DrawFinderPattern(modules, isFunction, 3, 3);
			DrawFinderPattern(modules, isFunction, size - 4, 3);
			DrawFinderPattern(modules, isFunction, 3, size - 4);

			// Alignment patterns
			int[] coords = AlignmentCoords[version - 1];
			int numAlign = coords.Length;
			for (int i = 0; i < numAlign; i++)
			{
				for (int j = 0; j < numAlign; j++)
				{
					// Skip corners occupied by finder patterns
					if ((i == 0 && j == 0) || (i == 0 && j == numAlign - 1) || (i == numAlign - 1 && j == 0))
						continue;
					DrawAlignmentPattern(modules, isFunction, coords[i], coords[j]);
				}
			}

			// Reserve format info areas (and dark module)
			DrawFormatBits(modules, isFunction, 0);

			// Reserve version info areas for version >= 7
			if (version >= 7)
				DrawVersionBits(modules, isFunction, version);
		}

		private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
		{
			int size = modules.GetLength(0);
			for (int dy = -4; dy <= 4; dy++)
			{
				for (int dx = -4; dx <= 4; dx++)
				{
					int x = cx + dx;
					int y = cy + dy;
					if (x < 0 || x >= size || y < 0 || y >= size) continue;
					int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
					bool dark = dist != 2 && dist != 4;
					SetFunctionModule(modules, isFunction, x, y, dark);
				}
			}
		}

		private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int cx, int cy)
		{
			for (int dy = -2; dy <= 2; dy++)
			{
				for (int dx = -2; dx <= 2; dx++)
				{
					int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
					SetFunctionModule(modules, isFunction, cx + dx, cy + dy, dist != 1);
				}
			}
		}

		private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int mask)
		{
			int size = modules.GetLength(0);
			int data = (EccLevelMFormatBits << 3) | mask;
			int rem = data;
			for (int i = 0; i < 10; i++)
				rem = (rem << 1) ^ ((rem >> 9) * 0x537);
			int bits = ((data << 10) | rem) ^ FormatMask;

			// First copy (around top-left finder)
			for (int i = 0; i <= 5; i++)
				SetFunctionModule(modules, isFunction, 8, i, GetBit(bits, i));
			SetFunctionModule(modules, isFunction, 8, 7, GetBit(bits, 6));
			SetFunctionModule(modules, isFunction, 8, 8, GetBit(bits, 7));
			SetFunctionModule(modules, isFunction, 7, 8, GetBit(bits, 8));
			for (int i = 9; i < 15; i++)
				SetFunctionModule(modules, isFunction, 14 - i, 8, GetBit(bits, i));

			// Second copy (top-right and bottom-left)
			for (int i = 0; i < 8; i++)
				SetFunctionModule(modules, isFunction, size - 1 - i, 8, GetBit(bits, i));
			for (int i = 8; i < 15; i++)
				SetFunctionModule(modules, isFunction, 8, size - 15 + i, GetBit(bits, i));

			// Dark module
			SetFunctionModule(modules, isFunction, 8, size - 8, true);
		}

		private static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int version)
		{
			int size = modules.GetLength(0);
			int rem = version;
			for (int i = 0; i < 12; i++)
				rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
			int bits = (version << 12) | rem;

			for (int i = 0; i < 18; i++)
			{
				bool bit = GetBit(bits, i);
				int a = size - 11 + i % 3;
				int b = i / 3;
				SetFunctionModule(modules, isFunction, a, b, bit);
				SetFunctionModule(modules, isFunction, b, a, bit);
			}
		}

		private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] data)
		{
			int size = modules.GetLength(0);
			int bitIndex = 0;
			int totalBits = data.Length * 8;

			for (int right = size - 1; right >= 1; right -= 2)
			{
				if (right == 6) right = 5; // Skip vertical timing column
				for (int vert = 0; vert < size; vert++)
				{
					bool upward = ((right + 1) & 2) == 0;
					int y = upward ? size - 1 - vert : vert;
					for (int j = 0; j < 2; j++)
					{
						int x = right - j;
						if (isFunction[y, x]) continue;
						bool dark = false;
						if (bitIndex < totalBits)
							dark = ((data[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
						modules[y, x] = dark;
						bitIndex++;
					}
				}
			}
		}

		private static int SelectBestMask(bool[,] modules, bool[,] isFunction, int version)
		{
			int bestMask = 0;
			int bestPenalty = int.MaxValue;

			for (int mask = 0; mask < 8; mask++)
			{
				ApplyMask(modules, isFunction, mask);
				DrawFormatBits(modules, isFunction, mask);
				int penalty = ComputePenalty(modules);
				if (penalty < bestPenalty)
				{
					bestPenalty = penalty;
					bestMask = mask;
				}
				ApplyMask(modules, isFunction, mask); // Undo XOR
			}

			return bestMask;
		}

		internal static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
		{
			int size = modules.GetLength(0);
			for (int y = 0; y < size; y++)
			{
				for (int x = 0; x < size; x++)
				{
					if (isFunction[y, x]) continue;
					if (ShouldInvert(mask, x, y))
						modules[y, x] = !modules[y, x];
				}
			}
		}

		internal static bool ShouldInvert(int mask, int x, int y) => mask switch
		{
			0 => (x + y) % 2 == 0,
			1 => y % 2 == 0,
			2 => x % 3 == 0,
			3 => (x + y) % 3 == 0,
			4 => (x / 3 + y / 2) % 2 == 0,
			5 => (x * y) % 2 + (x * y) % 3 == 0,
			6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
			7 => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
			_ => false
		};

		private static int ComputePenalty(bool[,] modules)
		{
			int size = modules.GetLength(0);
			int penalty = 0;

			// Rule 1: Adjacent modules in row/column of same color
			for (int y = 0; y < size; y++)
			{
				int run = 1;
				for (int x = 1; x < size; x++)
				{
					if (modules[y, x] == modules[y, x - 1])
					{
						run++;
						if (run == 5) penalty += 3;
						else if (run > 5) penalty += 1;
					}
					else run = 1;
				}
			}

			for (int x = 0; x < size; x++)
			{
				int run = 1;
				for (int y = 1; y < size; y++)
				{
					if (modules[y, x] == modules[y - 1, x])
					{
						run++;
						if (run == 5) penalty += 3;
						else if (run > 5) penalty += 1;
					}
					else run = 1;
				}
			}

			// Rule 2: 2x2 blocks of same color
			for (int y = 0; y < size - 1; y++)
			{
				for (int x = 0; x < size - 1; x++)
				{
					bool c = modules[y, x];
					if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
						penalty += 3;
				}
			}

			// Rule 3: Finder-like 1:1:3:1:1 patterns
			for (int y = 0; y < size; y++)
			{
				for (int x = 0; x <= size - 11; x++)
				{
					if (MatchesFinderLikeRow(modules, y, x))
						penalty += 40;
				}
			}

			for (int x = 0; x < size; x++)
			{
				for (int y = 0; y <= size - 11; y++)
				{
					if (MatchesFinderLikeCol(modules, y, x))
						penalty += 40;
				}
			}

			// Rule 4: Dark/light balance
			int dark = 0;
			for (int y = 0; y < size; y++)
				for (int x = 0; x < size; x++)
					if (modules[y, x]) dark++;

			int total = size * size;
			int k = Math.Abs(dark * 20 - total * 10) / total;
			penalty += k * 10;

			return penalty;
		}

		private static bool MatchesFinderLikeRow(bool[,] m, int y, int x) =>
			(m[y, x] && !m[y, x + 1] && m[y, x + 2] && m[y, x + 3] && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6] &&
			 !m[y, x + 7] && !m[y, x + 8] && !m[y, x + 9] && !m[y, x + 10]) ||
			(!m[y, x] && !m[y, x + 1] && !m[y, x + 2] && !m[y, x + 3] && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6] &&
			 m[y, x + 7] && m[y, x + 8] && !m[y, x + 9] && m[y, x + 10]);

		private static bool MatchesFinderLikeCol(bool[,] m, int y, int x) =>
			(m[y, x] && !m[y + 1, x] && m[y + 2, x] && m[y + 3, x] && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x] &&
			 !m[y + 7, x] && !m[y + 8, x] && !m[y + 9, x] && !m[y + 10, x]) ||
			(!m[y, x] && !m[y + 1, x] && !m[y + 2, x] && !m[y + 3, x] && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x] &&
			 m[y + 7, x] && m[y + 8, x] && !m[y + 9, x] && m[y + 10, x]);

		private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int x, int y, bool dark)
		{
			modules[y, x] = dark;
			isFunction[y, x] = true;
		}

		private static bool GetBit(int value, int bitIndex) => ((value >> bitIndex) & 1) != 0;

		private sealed class BitWriter
		{
			private readonly byte[] buffer;
			public int BitLength { get; private set; }

			public BitWriter(int capacityBits) => buffer = new byte[(capacityBits + 7) / 8];

			public void Append(int value, int bitCount)
			{
				for (int i = bitCount - 1; i >= 0; i--)
				{
					if (((value >> i) & 1) != 0)
						buffer[BitLength >> 3] |= (byte)(1 << (7 - (BitLength & 7)));
					BitLength++;
				}
			}

			public byte[] ToByteArray(int length)
			{
				byte[] output = new byte[length];
				Array.Copy(buffer, output, Math.Min(buffer.Length, length));
				return output;
			}
		}
	}
}
