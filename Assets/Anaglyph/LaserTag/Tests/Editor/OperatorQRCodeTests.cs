using System;
using Anaglyph.LaserTag.Operator;
using Anaglyph.XR.QRCodes;
using NUnit.Framework;
using UnityEngine;

namespace Anaglyph.LaserTag.Tests.Editor
{
	public class OperatorQRCodeTests
	{
		[TestCase("192.168.1.42")]
		[TestCase("10.0.0.1")]
		[TestCase("172.16.254.1")]
		public void LanPayload_RoundTrips(string ip)
		{
			string payload = OperatorQRCode.FormatLanPayload(ip);
			Assert.That(OperatorQRCode.TryParse(payload, out OperatorQRCode.Target target), Is.True);
			Assert.That(target.kind, Is.EqualTo(OperatorQRCode.ConnectionKind.Lan));
			Assert.That(target.address, Is.EqualTo(ip));
		}

		[Test]
		public void RelayPayload_RoundTrips()
		{
			string payload = OperatorQRCode.FormatRelayPayload("ROOM42");
			Assert.That(OperatorQRCode.TryParse(payload, out OperatorQRCode.Target target), Is.True);
			Assert.That(target.kind, Is.EqualTo(OperatorQRCode.ConnectionKind.Relay));
			Assert.That(target.address, Is.EqualTo("ROOM42"));
		}

		[TestCase("")]
		[TestCase("https://example.com")]
		[TestCase("lasertag://lan/not-an-ip")]
		[TestCase("lasertag://relay/")]
		public void InvalidPayload_IsRejected(string payload)
		{
			Assert.That(OperatorQRCode.TryParse(payload, out _), Is.False);
		}

		[TestCase("hi")]
		[TestCase("lasertag://lan/192.168.1.42")]
		[TestCase("lasertag://lan/192.168.100.255")]
		[TestCase("lasertag://relay/ABCDEFGH12345678")]
		[TestCase("This is a longer payload that requires a multi-block Version 4+ QR code with Reed-Solomon interleaving!")]
		public void EncoderAndDecoder_ModulesRoundTrip(string text)
		{
			bool[,] modules = QRCodeEncoder.Encode(text);
			Assert.That(QRCodeDecoder.TryDecodeModules(modules, out string decoded), Is.True);
			Assert.That(decoded, Is.EqualTo(text));
		}

		[TestCase("lasertag://lan/192.168.1.42")]
		[TestCase("lasertag://lan/10.20.30.40")]
		[TestCase("lasertag://relay/TESTROOM")]
		public void EncoderAndDecoder_FullImageRoundTrip(string text)
		{
			Texture2D tex = QRCodeEncoder.CreateTexture(text, pixelsPerModule: 8, quietZoneModules: 4);
			try
			{
				Color32[] pixels = tex.GetPixels32();
				int width = tex.width;
				int height = tex.height;
				byte[] gray = new byte[width * height];

				// Flip Y from Texture2D (bottom-up) to camera image (top-down)
				for (int y = 0; y < height; y++)
				{
					int srcRow = (height - 1 - y) * width;
					int dstRow = y * width;
					for (int x = 0; x < width; x++)
						gray[dstRow + x] = pixels[srcRow + x].r;
				}

				Assert.That(QRCodeDecoder.TryDecode(gray, width, height, out string decoded), Is.True);
				Assert.That(decoded, Is.EqualTo(text));
			}
			finally
			{
				UnityEngine.Object.DestroyImmediate(tex);
			}
		}

		[TestCase("lasertag://lan/192.168.1.42", 0.35f)]
		[TestCase("lasertag://lan/192.168.1.42", -0.4f)]
		[TestCase("This is a longer payload that requires a multi-block Version 4+ QR code with Reed-Solomon interleaving!", 0.35f)]
		[TestCase("This is a longer payload that requires a multi-block Version 4+ QR code with Reed-Solomon interleaving!", -0.4f)]
		public void Decoder_ReadsCodeTiltedAwayFromCamera(string text, float farSideShrink)
		{
			bool[,] modules = QRCodeEncoder.Encode(text);
			Assume.That(modules.GetLength(0), Is.GreaterThanOrEqualTo(29), "needs version 3+ for an alignment pattern");

			byte[] gray = RenderTilted(modules, nearModulePixels: 9f, farSideShrink, out int width, out int height);

			Assert.That(QRCodeDecoder.TryDecode(gray, width, height, out string decoded), Is.True);
			Assert.That(decoded, Is.EqualTo(text));
		}

		/// <summary>
		/// Renders the code turned about its vertical axis: the right edge is scaled by 1 / (1 + farSideShrink),
		/// so modules shrink across the code as under a real perspective view.
		/// </summary>
		private static byte[] RenderTilted(bool[,] modules, float nearModulePixels, float farSideShrink, out int width, out int height)
		{
			const int quietModules = 4;
			const int marginPixels = 20;
			int size = modules.GetLength(0);
			float total = size + 2 * quietModules;
			float k = farSideShrink / total;
			float maxScale = Mathf.Max(1f, 1f / (1f + farSideShrink));

			width = Mathf.CeilToInt(nearModulePixels * total * maxScale) + 2 * marginPixels;
			height = Mathf.CeilToInt(nearModulePixels * total * maxScale) + 2 * marginPixels;
			float centerY = height * 0.5f;
			byte[] gray = new byte[width * height];

			for (int py = 0; py < height; py++)
			{
				for (int px = 0; px < width; px++)
				{
					// Inverse of x = s*u / (1 + k*u), y = s*(v - total/2) / (1 + k*u)
					float x = px + 0.5f - marginPixels;
					float u = x / (nearModulePixels - x * k);
					float w = 1f + k * u;
					float v = (py + 0.5f - centerY) * w / nearModulePixels + total * 0.5f;

					int mx = Mathf.FloorToInt(u) - quietModules;
					int my = Mathf.FloorToInt(v) - quietModules;
					bool inCode = w > 0f && mx >= 0 && mx < size && my >= 0 && my < size;
					gray[py * width + px] = inCode && modules[my, mx] ? (byte)40 : (byte)210;
				}
			}

			return gray;
		}

		[Test]
		public void Decoder_CorrectsBitErrorsViaReedSolomon()
		{
			const string text = "lasertag://lan/192.168.1.42";
			bool[,] modules = QRCodeEncoder.Encode(text);
			int size = modules.GetLength(0);

			// Corrupt 3 data modules near the bottom-right corner
			modules[size - 1, size - 1] = !modules[size - 1, size - 1];
			modules[size - 2, size - 2] = !modules[size - 2, size - 2];
			modules[size - 3, size - 1] = !modules[size - 3, size - 1];

			Assert.That(QRCodeDecoder.TryDecodeModules(modules, out string decoded), Is.True);
			Assert.That(decoded, Is.EqualTo(text));
		}
	}
}
