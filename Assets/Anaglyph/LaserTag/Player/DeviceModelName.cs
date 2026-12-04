using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>
	/// The marketed name of this device where it can be told from <see cref="SystemInfo.deviceModel"/>,
	/// otherwise that raw value. iOS reports hardware identifiers ("iPhone16,1").
	/// </summary>
	public static class DeviceModelName
	{
		private static readonly Dictionary<string, string> AppleIdentifiers = new()
		{
			["iPhone11,2"] = "iPhone XS",
			["iPhone11,4"] = "iPhone XS Max",
			["iPhone11,6"] = "iPhone XS Max",
			["iPhone11,8"] = "iPhone XR",
			["iPhone12,1"] = "iPhone 11",
			["iPhone12,3"] = "iPhone 11 Pro",
			["iPhone12,5"] = "iPhone 11 Pro Max",
			["iPhone12,8"] = "iPhone SE (2nd gen)",
			["iPhone13,1"] = "iPhone 12 mini",
			["iPhone13,2"] = "iPhone 12",
			["iPhone13,3"] = "iPhone 12 Pro",
			["iPhone13,4"] = "iPhone 12 Pro Max",
			["iPhone14,2"] = "iPhone 13 Pro",
			["iPhone14,3"] = "iPhone 13 Pro Max",
			["iPhone14,4"] = "iPhone 13 mini",
			["iPhone14,5"] = "iPhone 13",
			["iPhone14,6"] = "iPhone SE (3rd gen)",
			["iPhone14,7"] = "iPhone 14",
			["iPhone14,8"] = "iPhone 14 Plus",
			["iPhone15,2"] = "iPhone 14 Pro",
			["iPhone15,3"] = "iPhone 14 Pro Max",
			["iPhone15,4"] = "iPhone 15",
			["iPhone15,5"] = "iPhone 15 Plus",
			["iPhone16,1"] = "iPhone 15 Pro",
			["iPhone16,2"] = "iPhone 15 Pro Max",
			["iPhone17,1"] = "iPhone 16 Pro",
			["iPhone17,2"] = "iPhone 16 Pro Max",
			["iPhone17,3"] = "iPhone 16",
			["iPhone17,4"] = "iPhone 16 Plus",
			["iPhone17,5"] = "iPhone 16e",
			["iPhone18,1"] = "iPhone 17 Pro",
			["iPhone18,2"] = "iPhone 17 Pro Max",
			["iPhone18,3"] = "iPhone 17",
			["iPhone18,4"] = "iPhone Air",
		};

		public static string Current => Describe(SystemInfo.deviceModel);

		public static string Describe(string rawModel)
		{
			if (string.IsNullOrEmpty(rawModel) || rawModel == SystemInfo.unsupportedIdentifier)
				return "";

			return AppleIdentifiers.TryGetValue(rawModel, out string appleName) ? appleName : rawModel;
		}
	}
}
