using System;
using System.Net;
using Anaglyph.Netcode;
using Anaglyph.XR.QRCodes;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;

namespace Anaglyph.LaserTag.Operator
{
	/// <summary>
	/// Encodes and parses the QR code payload an operator displays so headsets and phones
	/// can connect with a glance.
	/// </summary>
	public static class OperatorQRCode
	{
		private const string LanPrefix = "lasertag://lan/";
		private const string RelayPrefix = "lasertag://relay/";

		public enum ConnectionKind
		{
			Lan,
			Relay
		}

		public readonly struct Target
		{
			public readonly ConnectionKind kind;
			public readonly string address;

			public Target(ConnectionKind kind, string address)
			{
				this.kind = kind;
				this.address = address;
			}
		}

		/// <summary>Formats a LAN IPv4 address as a Lasertag operator QR payload.</summary>
		public static string FormatLanPayload(string ipAddress) =>
			string.IsNullOrWhiteSpace(ipAddress) ? null : LanPrefix + ipAddress.Trim();

		/// <summary>Formats a Unity Services relay room code as a Lasertag operator QR payload.</summary>
		public static string FormatRelayPayload(string roomCode) =>
			string.IsNullOrWhiteSpace(roomCode) ? null : RelayPrefix + roomCode.Trim();

		/// <summary>
		/// Returns the QR payload for the current operator session (or local LAN address
		/// when hosting has not started yet), or null if no address is available.
		/// </summary>
		public static string GetCurrentOperatorPayload()
		{
			NetworkTransport transport = NetworkManager.Singleton?.NetworkConfig?.NetworkTransport;
			if (NetcodeManagement.State == NetcodeState.Connected && transport != null)
			{
				if (string.Equals(transport.GetType().Name, "DistributedAuthorityTransport", StringComparison.Ordinal))
					return FormatRelayPayload(NetcodeManagement.CurrentSessionName);

				if (transport is UnityTransport unityTransport &&
				    !string.IsNullOrWhiteSpace(unityTransport.ConnectionData.Address) &&
				    unityTransport.ConnectionData.Address != NetcodeManagement.DefaultIP)
				{
					return FormatLanPayload(unityTransport.ConnectionData.Address);
				}
			}

			return FormatLanPayload(OperatorHost.LocalAddress);
		}

		/// <summary>Generates a point-filtered QR code texture for <paramref name="payload"/>.</summary>
		public static Texture2D CreateTexture(string payload, int pixelsPerModule = 16, int quietZoneModules = 4) =>
			QRCodeEncoder.CreateTexture(payload, pixelsPerModule, quietZoneModules);

		/// <summary>Parses a decoded QR string into a Lasertag operator connection target.</summary>
		public static bool TryParse(string payload, out Target target)
		{
			target = default;
			if (string.IsNullOrWhiteSpace(payload))
				return false;

			string trimmed = payload.Trim();

			if (trimmed.StartsWith(LanPrefix, StringComparison.OrdinalIgnoreCase))
			{
				string ip = trimmed.Substring(LanPrefix.Length).Trim();
				if (IPAddress.TryParse(ip, out _))
				{
					target = new Target(ConnectionKind.Lan, ip);
					return true;
				}
				return false;
			}

			if (trimmed.StartsWith(RelayPrefix, StringComparison.OrdinalIgnoreCase))
			{
				string room = trimmed.Substring(RelayPrefix.Length).Trim();
				if (!string.IsNullOrEmpty(room))
				{
					target = new Target(ConnectionKind.Relay, room);
					return true;
				}
				return false;
			}

			return false;
		}
	}
}
