using System;
using System.Collections.Generic;
using System.Threading;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode;
using Anaglyph.XR.DepthKit.EnvScanning;
using Anaglyph.XR.SharedSpaces;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.Localization;

namespace Anaglyph.LaserTag.Operator
{
	/// <summary>
	/// What the operator machine does whether or not a panel is showing it: host a LAN
	/// session, delegate shared-anchor creation to a headset, and report connected headsets.
	/// The operator machine does not play.
	/// </summary>
	public static class OperatorHost
	{
		/// <summary>A connected machine. The avatar is null until that headset spawns one.</summary>
		public readonly struct ConnectedClient
		{
			public readonly ulong clientId;
			public readonly bool isThisServer;
			public readonly PlayerAvatar avatar;

			public ConnectedClient(ulong clientId, bool isThisServer, PlayerAvatar avatar)
			{
				this.clientId = clientId;
				this.isThisServer = isThisServer;
				this.avatar = avatar;
			}
		}

		public static bool IsHosting => NetworkManager.Singleton != null &&
		                                NetworkManager.Singleton.IsListening;

		/// <summary>The IP an operator reads out to the room, session up or not.</summary>
		public static string LocalAddress => NetcodeManagement.GetLocalIPv4();

		public static string SessionAddress => GetSessionAddress(LocalAddress);

		public static string GetSessionAddress(string localAddress)
		{
			if (NetcodeManagement.State != NetcodeState.Connected) return "";
			NetworkTransport currentTransport = NetworkManager.Singleton.NetworkConfig.NetworkTransport;
			if (string.Equals(currentTransport.GetType().Name, "DistributedAuthorityTransport", StringComparison.Ordinal))
				return MenuCopy.Format("OperatorMenu", "address.relay", NetcodeManagement.CurrentSessionName);
			if (currentTransport is UnityTransport)
				return string.IsNullOrEmpty(localAddress) ? "" : MenuCopy.Format("OperatorMenu", "address.lan", localAddress);
			return currentTransport.GetType().Name;
		}

		/// <summary>
		/// Waits for the networking prefabs to spawn, then hosts.
		/// Returns the reason hosting failed, or an empty string.
		/// </summary>
		public static async Awaitable<LocalizedString> StartSessionAsync(CancellationToken cancellationToken)
		{
			while (NetworkManager.Singleton == null || ColocationManager.Instance == null ||
			       SpaceManager.Instance == null)
				await Awaitable.NextFrameAsync(cancellationToken);

			TryStartHosting(out LocalizedString error);

			EnvMesher.Instance.SetChunksVisible(true);

			return error;
		}

		public static bool TryStartHosting(out LocalizedString error)
		{
			error = null;

			if (NetworkManager.Singleton == null)
			{
				error = MenuCopy.String("OperatorMenu", "error.network-unavailable");
				return false;
			}
			if (!NetcodeManagement.CanStart)
			{
				error = MenuCopy.String("OperatorMenu", "error.already-hosting");
				return false;
			}

			ColocationManager colocation = ColocationManager.Instance;
			if (colocation == null)
			{
				error = MenuCopy.String("OperatorMenu", "error.colocation-unavailable");
				return false;
			}

			PlayerAvatarSpawner.Instance?.SetIsParticipating(false);

			try
			{
				if (NetcodeManagement.TryStartLanHost()) return true;
				error = MenuCopy.String("OperatorMenu", "error.lan-host-start", NetcodeManagement.port);
				return false;
			}
			catch (Exception exception)
			{
				error = MenuCopy.String("OperatorMenu", "error.host-start", exception.Message);
				Debug.LogException(exception);
				return false;
			}
		}

		public static IReadOnlyList<ConnectedClient> GetConnectedClients()
		{
			List<ConnectedClient> clients = new();
			GetConnectedClients(clients);
			return clients;
		}

		public static void GetConnectedClients(List<ConnectedClient> output)
		{
			output.Clear();
			NetworkManager manager = NetworkManager.Singleton;
			if (manager == null || !manager.IsListening) return;
			IReadOnlyList<ulong> ids = manager.ConnectedClientsIds;
			for (int i = 0; i < ids.Count; i++)
			{
				ulong clientId = ids[i];
				PlayerAvatar.All.TryGetValue(clientId, out PlayerAvatar avatar);
				output.Add(new ConnectedClient(
					clientId, clientId == manager.LocalClientId, avatar));
			}
		}
	}
}
