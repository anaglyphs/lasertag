using Anaglyph.Netcode;
using Anaglyph.XR;
using UnityEngine;

namespace Anaglyph.LaserTag
{
	/// <summary>The headset runs at full performance only while it is in or joining a session.</summary>
	public static class PerformanceFollowsSession
	{
		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
		private static void Follow()
		{
			NetcodeManagement.StateChanged += state => XRDisplaySettings.Busy = state != NetcodeState.Disconnected;
			XRDisplaySettings.Busy = NetcodeManagement.State != NetcodeState.Disconnected;
		}
	}
}
