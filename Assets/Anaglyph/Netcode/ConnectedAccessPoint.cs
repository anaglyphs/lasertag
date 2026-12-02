using UnityEngine;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
#endif

namespace Anaglyph.Netcode
{
	/// <summary>
	/// The Wi-Fi access point an Android device is connected to, as a hint at which place this
	/// is. Android gives it only with the fine location permission and location turned on.
	/// A Wi-Fi Direct group moves with its owner, so it is no place.
	/// </summary>
	public static class ConnectedAccessPoint
	{
#if UNITY_ANDROID && !UNITY_EDITOR
		private const string LocationPermission = "android.permission.ACCESS_FINE_LOCATION";
		private const string WithheldId = "02:00:00:00:00:00", WifiDirectNamePrefix = "\"DIRECT-";
#endif
		private const float SecondsAReadIsGoodFor = 10f;

		private static string lastRead;
		private static float lastReadAt = float.NegativeInfinity;
#if UNITY_ANDROID && !UNITY_EDITOR
		private static bool accessRequested;
#endif

		/// <summary>Asks for the permission the id needs, once a launch; a refusal leaves <see cref="Id"/> null.</summary>
		public static void RequestAccess()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (accessRequested || Permission.HasUserAuthorizedPermission(LocationPermission)) return;
			accessRequested = true;
			Permission.RequestUserPermission(LocationPermission);
#endif
		}

		/// <summary>The access point's hardware address in lower case, or null when there is none to tell.</summary>
		public static string Id
		{
			get
			{
				if (Time.realtimeSinceStartup - lastReadAt < SecondsAReadIsGoodFor) return lastRead;
				lastReadAt = Time.realtimeSinceStartup;
				lastRead = Read();
				return lastRead;
			}
		}

		private static string Read()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (!Permission.HasUserAuthorizedPermission(LocationPermission)) return null;
			try
			{
				using AndroidJavaClass player = new("com.unity3d.player.UnityPlayer");
				using AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity");
				using AndroidJavaObject context = activity.Call<AndroidJavaObject>("getApplicationContext");
				using AndroidJavaObject wifi = context.Call<AndroidJavaObject>("getSystemService", "wifi");
				using AndroidJavaObject connection = wifi?.Call<AndroidJavaObject>("getConnectionInfo");
				string id = connection?.Call<string>("getBSSID");
				string name = connection?.Call<string>("getSSID");
				if (string.IsNullOrEmpty(id) || id == WithheldId) return null;
				if (name != null && name.StartsWith(WifiDirectNamePrefix)) return null;
				return id.ToLowerInvariant();
			}
			catch (AndroidJavaException e)
			{
				Debug.LogWarning($"[{nameof(ConnectedAccessPoint)}] {e.Message}");
				return null;
			}
#else
			return null;
#endif
		}
	}
}
