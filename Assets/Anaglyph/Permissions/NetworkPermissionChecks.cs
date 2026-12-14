using System;
using UnityEngine;

namespace Anaglyph.Permissions
{
	/// <summary>
	/// Android permissions for local networking: location to read the connected Wi-Fi access point
	/// (a hint at which space this is, and Wi-Fi Direct before Android 13), and nearby devices for
	/// Wi-Fi Direct from Android 13. Neither exists elsewhere, so both are NotRequired there.
	/// </summary>
	public static class NetworkPermissionChecks
	{
		public const string LocationPermission = "android.permission.ACCESS_FINE_LOCATION";
		public const string NearbyDevicesPermission = "android.permission.NEARBY_WIFI_DEVICES";

		private static readonly string[] locationCandidates = { LocationPermission };
		private static readonly string[] nearbyDevicesCandidates = { NearbyDevicesPermission };

		public static PermissionAuthorization CheckLocation() =>
			AndroidPermissionChecks.CheckPreferredPermission(locationCandidates).authorization;

		public static PermissionAuthorization CheckNearbyDevices() =>
			AndroidPermissionChecks.CheckPreferredPermission(nearbyDevicesCandidates).authorization;

		public static void RequestLocation(Action<PermissionRequestResult> completed) =>
			AndroidPermissionChecks.RequestPreferredPermission(locationCandidates, completed);

		/// <summary>The system's location switch: off, Android withholds the connected access point even with the permission.</summary>
		public static bool IsLocationServiceOn()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			try
			{
				using AndroidJavaObject activity = CurrentActivity();
				using AndroidJavaObject locationManager = activity.Call<AndroidJavaObject>("getSystemService", "location");
				return locationManager == null || locationManager.Call<bool>("isLocationEnabled");
			}
			catch (AndroidJavaException exception)
			{
				Debug.LogWarning($"[{nameof(NetworkPermissionChecks)}] {exception.Message}");
				return true;
			}
#else
			return true;
#endif
		}

		/// <summary>Opens the system's location page, or its main settings where there is none.</summary>
		public static void OpenLocationSettings()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (!TryStartSettings("android.settings.LOCATION_SOURCE_SETTINGS"))
				TryStartSettings("android.settings.SETTINGS");
#else
			Debug.LogWarning("Location settings can only be opened from an Android player.");
#endif
		}

#if UNITY_ANDROID && !UNITY_EDITOR
		private static AndroidJavaObject CurrentActivity()
		{
			using AndroidJavaClass unityPlayer = new("com.unity3d.player.UnityPlayer");
			return unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
		}

		private static bool TryStartSettings(string action)
		{
			try
			{
				using AndroidJavaObject activity = CurrentActivity();
				using AndroidJavaObject intent = new("android.content.Intent", action);
				activity.Call("startActivity", intent);
				return true;
			}
			catch (AndroidJavaException exception)
			{
				Debug.LogWarning($"[{nameof(NetworkPermissionChecks)}] {action}: {exception.Message}");
				return false;
			}
		}
#endif

		public static void RequestNearbyDevices(Action<PermissionRequestResult> completed) =>
			AndroidPermissionChecks.RequestPreferredPermission(nearbyDevicesCandidates, completed);
	}
}
