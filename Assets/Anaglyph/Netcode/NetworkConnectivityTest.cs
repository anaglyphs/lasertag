using UnityEngine;
#if UNITY_IOS && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace Anaglyph.Netcode
{
	public enum NetworkState
	{
		/// <summary>The Wi-Fi radio is switched off and no other connection exists. Wi-Fi Direct can't work either.</summary>
		WifiOff,
		NoConnection,
		LocalNetworkOnly,
		FullInternet
	}

	/// <summary>Separates Wi-Fi power, a reachable LAN interface and internet access.</summary>
	public static class NetworkConnectivityTest
	{
#if UNITY_EDITOR

		/// Set from the Lasertag Simulation Settings window.
		public static NetworkState SimulatedNetworkState { get; set; } =
			NetworkState.FullInternet;

#endif

		public static bool HasLocalNetwork
		{
			get
			{
#if UNITY_EDITOR
				return SimulatedNetworkState is NetworkState.LocalNetworkOnly or NetworkState.FullInternet;
#elif UNITY_ANDROID || UNITY_IOS
				return LocalIPv4 != null;
#else
				return Application.internetReachability == NetworkReachability.ReachableViaLocalAreaNetwork;
#endif
			}
		}

#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
		private static string address;
		private static float nextAddressCheck;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetAddress()
		{
			address = null;
			nextAddressCheck = 0;
		}

		// Several nearby advertisements can arrive together. Share a short-lived interface snapshot.
		public static string LocalIPv4
		{
			get
			{
				float now = Time.realtimeSinceStartup;
				if (now < nextAddressCheck) return address;
				nextAddressCheck = now + 0.25f;
#if UNITY_ANDROID
				try
				{
					address = FindLocalAddress();
				}
				catch (AndroidJavaException)
				{
					// Network details can disappear while the device changes networks.
					address = null;
				}
#else
				uint ip = AnaglyphLocalIPv4();
				address = ip == 0 ? null : $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}";
#endif
				return address;
			}
		}
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
		private static string FindLocalAddress()
		{
			const int wifi = 1, ethernet = 3, vpn = 4;
			using AndroidJavaClass unityPlayer = new("com.unity3d.player.UnityPlayer");
			using AndroidJavaObject activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
			using AndroidJavaObject manager = activity.Call<AndroidJavaObject>("getSystemService", "connectivity");
			// An offline Wi-Fi network can coexist with a cellular default route.
			AndroidJavaObject[] networks = manager.Call<AndroidJavaObject[]>("getAllNetworks");
			try
			{
				foreach (AndroidJavaObject network in networks)
				{
					using AndroidJavaObject capabilities = manager.Call<AndroidJavaObject>("getNetworkCapabilities", network);
					if (capabilities == null || capabilities.Call<bool>("hasTransport", vpn)) continue;
					if (!capabilities.Call<bool>("hasTransport", wifi) &&
					    !capabilities.Call<bool>("hasTransport", ethernet)) continue;

					using AndroidJavaObject properties = manager.Call<AndroidJavaObject>("getLinkProperties", network);
					if (properties == null) continue;
					using AndroidJavaObject links = properties.Call<AndroidJavaObject>("getLinkAddresses");
					int count = links.Call<int>("size");
					for (int i = 0; i < count; i++)
					{
						using AndroidJavaObject link = links.Call<AndroidJavaObject>("get", i);
						using AndroidJavaObject ip = link.Call<AndroidJavaObject>("getAddress");
						string text = ip.Call<string>("getHostAddress");
						if (string.IsNullOrEmpty(text) || text.Contains(':') ||
						    ip.Call<bool>("isAnyLocalAddress") || ip.Call<bool>("isLoopbackAddress") ||
						    ip.Call<bool>("isLinkLocalAddress")) continue;
						return text;
					}
				}
				return null;
			}
			finally
			{
				foreach (AndroidJavaObject network in networks) network.Dispose();
			}
		}
#endif

		public static NetworkState GetNetworkState()
		{
#if UNITY_EDITOR

			return SimulatedNetworkState;

#elif UNITY_ANDROID

			const int internet = 12, validated = 16;
			using AndroidJavaClass unityPlayer = new("com.unity3d.player.UnityPlayer");
			using AndroidJavaObject activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
			using AndroidJavaObject manager = activity.Call<AndroidJavaObject>("getSystemService", "connectivity");
			using AndroidJavaObject network = manager.Call<AndroidJavaObject>("getActiveNetwork");
			using AndroidJavaObject capabilities = network == null ? null :
				manager.Call<AndroidJavaObject>("getNetworkCapabilities", network);
			if (capabilities != null && capabilities.Call<bool>("hasCapability", internet) &&
			    capabilities.Call<bool>("hasCapability", validated)) return NetworkState.FullInternet;
#else
			// iOS and desktops can't tell a validated internet connection from a local one
			if (Application.internetReachability != NetworkReachability.NotReachable)
				return NetworkState.FullInternet;
#endif
#if !UNITY_EDITOR
			if (HasLocalNetwork) return NetworkState.LocalNetworkOnly;
			return IsWifiEnabled() ? NetworkState.NoConnection : NetworkState.WifiOff;
#endif
		}

		/// <summary>Whether the Wi-Fi radio is switched on, connected to a network or not.</summary>
		public static bool IsWifiEnabled()
		{
#if UNITY_EDITOR
			return SimulatedNetworkState != NetworkState.WifiOff;
#elif UNITY_ANDROID
			using AndroidJavaClass unityPlayer = new("com.unity3d.player.UnityPlayer");
			using AndroidJavaObject activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
			using AndroidJavaObject wifiManager = activity.Call<AndroidJavaObject>("getSystemService", "wifi");
			return wifiManager == null || wifiManager.Call<bool>("isWifiEnabled");
#elif UNITY_IOS
			return AnaglyphIsWifiEnabled() != 0;
#else
			return true;
#endif
		}

#if UNITY_IOS && !UNITY_EDITOR
		[DllImport("__Internal")] private static extern int AnaglyphIsWifiEnabled();
		[DllImport("__Internal")] private static extern uint AnaglyphLocalIPv4();
#endif
	}
}
