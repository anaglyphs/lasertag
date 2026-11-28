using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>Builds the Snapdragon Spaces (see-through AR glasses) APK from the "Snapdragon Spaces" build profile.</summary>
	public static class SpacesBuild
	{
		public const string ProfileName = "Snapdragon Spaces";
		public const string ProfilePath = "Assets/Settings/Build Profiles/Snapdragon Spaces.asset";
		private const string MenuItem = "Lasertag/Build Snapdragon Spaces APK";

		private static readonly OpenXRVariantBuild.Variant Variant = new()
		{
			ProfileName = ProfileName,
			ProfilePath = ProfilePath,
			AndroidAppId = "com.trev3d.lasertagspaces",
			ManifestPath = "Assets/Settings/Build Profiles/Snapdragon Spaces/AndroidManifest.xml",
			DefaultOutputPath = "Builds/Spaces/Lasertag Spaces.apk",
			EnabledFeatures = new[]
			{
				"Qualcomm.Snapdragon.Spaces.BaseRuntimeFeature",
				"Qualcomm.Snapdragon.Spaces.CameraAccessFeature",
				"Qualcomm.Snapdragon.Spaces.SpatialAnchorsFeature",
			},
			AlsoDisable = feature => IsAndroidXRFeature(feature) || UsesCompositionLayers(feature),
			Prepare = LaunchStandaloneOnGlasses,
		};

		private const string BaseRuntimeFeature = "Qualcomm.Snapdragon.Spaces.BaseRuntimeFeature";

		// UI underlays show through the scene's alpha, which the Spaces compositor ignores; without layers the UI draws in the scene
		private static bool UsesCompositionLayers(UnityEngine.XR.OpenXR.Features.OpenXRFeature feature) =>
			feature.GetType().FullName is "UnityEngine.XR.OpenXR.Features.CompositionLayers.OpenXRCompositionLayersFeature"
				or "Anaglyph.XR.UILayers.HeadLockedLayersFeature";

		private static bool IsAndroidXRFeature(UnityEngine.XR.OpenXR.Features.OpenXRFeature feature) =>
			feature.GetType().Namespace == "UnityEngine.XR.OpenXR.Features.Android";

		// Spaces' phone-tethered launch modes take the launcher entry off the app and add Kotlin 1.6.10, which Unity 6's Android Gradle plugin rejects
		private static void LaunchStandaloneOnGlasses(UnityEngine.XR.OpenXR.Features.OpenXRFeature[] features)
		{
			foreach (UnityEngine.XR.OpenXR.Features.OpenXRFeature feature in features)
			{
				if (feature.GetType().FullName != BaseRuntimeFeature) continue;
				SerializedObject settings = new(feature);
				settings.FindProperty("LaunchAppOnViewer").boolValue = false;
				settings.FindProperty("LaunchControllerOnHost").boolValue = false;
				settings.ApplyModifiedPropertiesWithoutUndo();
			}
		}

		[MenuItem(MenuItem)]
		public static void BuildFromMenu() => OpenXRVariantBuild.BuildFromMenu(Variant);

		/// <inheritdoc cref="OpenXRVariantBuild.BuildFromCommandLine"/>
		public static void BuildFromCommandLine() => OpenXRVariantBuild.BuildFromCommandLine(Variant);

		public static BuildReport Build(string outputPath, bool development = false) =>
			OpenXRVariantBuild.Build(Variant, outputPath, development);

		private class Guard : IPreprocessBuildWithReport
		{
			public int callbackOrder => -1000;

			public void OnPreprocessBuild(BuildReport report) => OpenXRVariantBuild.ThrowUnlessBuildingHere(ProfileName, MenuItem);
		}
	}
}
