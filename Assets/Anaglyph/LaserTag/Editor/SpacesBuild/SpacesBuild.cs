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

		private static readonly OpenXRVariantBuild.Variant Variant = new()
		{
			ProfileName = ProfileName,
			ProfilePath = ProfilePath,
			AndroidAppId = "com.trev3d.lasertagspaces",
			ManifestPath = "Assets/Settings/Build Profiles/Snapdragon Spaces/AndroidManifest.xml",
			EnabledFeatures = new[]
			{
				"Qualcomm.Snapdragon.Spaces.BaseRuntimeFeature",
				"Qualcomm.Snapdragon.Spaces.CameraAccessFeature",
				"Qualcomm.Snapdragon.Spaces.SpatialAnchorsFeature",
				FusionFeature,
			},
			AlsoDisable = feature => IsAndroidXRFeature(feature) || UsesCompositionLayers(feature),
			Prepare = features =>
			{
				LaunchStandaloneOnGlasses(features);
				AllowFusionInThisProject(features);
			},
			// Spaces refuses to build Dual Render Fusion with it on: CompanionScreen starts XR instead
			InitializeXROnStartup = false,
		};

		private const string BaseRuntimeFeature = "Qualcomm.Snapdragon.Spaces.BaseRuntimeFeature";
		// the menu on the touchscreen of a phone or compute unit the glasses plug into; does nothing on all-in-one glasses
		private const string FusionFeature = "Qualcomm.Snapdragon.Spaces.FusionFeature";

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

		// the rig is spawned at runtime, so Spaces finds none of its scene objects in the open scene; and it accepts
		// only OpenXR Plugin 1.15.0-pre.1, older than this project's
		private static void AllowFusionInThisProject(UnityEngine.XR.OpenXR.Features.OpenXRFeature[] features)
		{
			foreach (UnityEngine.XR.OpenXR.Features.OpenXRFeature feature in features)
			{
				if (feature.GetType().FullName != FusionFeature) continue;
				SerializedObject settings = new(feature);
				settings.FindProperty("ValidateOpenScene").boolValue = false;
				settings.FindProperty("IgnoreOpenXRVersion").boolValue = true;
				settings.ApplyModifiedPropertiesWithoutUndo();
			}
		}

		/// <summary>
		/// With Dual Render Fusion on, Spaces sets the Gradle project up for its phone controller screen: Kotlin 1.6.10
		/// and old support libraries, which Unity 6's Android Gradle plugin rejects. This app never opens that screen,
		/// so the setup is taken back out. Runs after Spaces' own step.
		/// </summary>
		private class RemovePhoneControllerGradleSetup : UnityEditor.Android.IPostGenerateGradleAndroidProject
		{
			private static readonly string[] PhoneControllerLines =
			{
				"android.enableJetifier=true",
				"com.android.support.constraint:constraint-layout",
				"com.google.android.material:material",
				"androidx.navigation:navigation-fragment-ktx",
				"androidx.navigation:navigation-ui-ktx",
				"androidx.lifecycle:lifecycle-livedata-ktx",
				"androidx.lifecycle:lifecycle-viewmodel-ktx",
				"androidx.databinding:viewbinding",
				"apply plugin: 'kotlin-android'",
				"buildFeatures { viewBinding true }",
				"org.jetbrains.kotlin.jvm",
			};

			public int callbackOrder => 1;

			public void OnPostGenerateGradleAndroidProject(string unityLibraryPath)
			{
				if (OpenXRVariantBuild.ProfileInProgress != ProfileName) return;
				string project = System.IO.Path.Combine(unityLibraryPath, "..");
				foreach (string file in new[] { "gradle.properties", "build.gradle", System.IO.Path.Combine("launcher", "build.gradle") })
				{
					string path = System.IO.Path.Combine(project, file);
					string[] lines = System.IO.File.ReadAllLines(path);
					string[] kept = System.Array.FindAll(lines, line => !System.Array.Exists(PhoneControllerLines, line.Contains));
					if (kept.Length != lines.Length) System.IO.File.WriteAllLines(path, kept);
				}
			}
		}

		[InitializeOnLoadMethod]
		private static void RegisterBuildButton() => OpenXRVariantBuild.RegisterBuildButton(Variant);

		private class Guard : IPreprocessBuildWithReport
		{
			public int callbackOrder => -1000;

			public void OnPreprocessBuild(BuildReport report) => OpenXRVariantBuild.ThrowUnlessBuildingHere(ProfileName);
		}
	}
}
