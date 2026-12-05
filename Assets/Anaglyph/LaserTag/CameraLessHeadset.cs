using Anaglyph.Permissions;
using Anaglyph.XR;

namespace Anaglyph.LaserTag
{
	/// <summary>
	/// A headset apps can read neither depth nor camera images from (Quest 2, Quest Pro). It
	/// can't map a place or match views, so it aligns only by an anchor a host shares through
	/// the headset runtime's cloud: both it and the host need the internet, and it can't host.
	/// </summary>
	public static class CameraLessHeadset
	{
#if UNITY_EDITOR
		/// Set from the device picked in the Lasertag Simulation Controls window.
		public static bool SimulatedInEditor { get; set; }
#endif

		public static bool IsThisDevice
		{
			get
			{
#if UNITY_EDITOR
				if (SimulatedInEditor) return true;
#endif
				// Depth-less headsets with camera access but no Meta shared anchors (Snapdragon Spaces) align by camera
				return !HandheldAR.IsActive &&
				       MetaPermissionChecks.CheckEnvironmentDepth() == CapabilitySupport.Unsupported &&
				       MetaPermissionChecks.CheckSharedSpatialAnchors().support == CapabilitySupport.Supported;
			}
		}
	}
}
