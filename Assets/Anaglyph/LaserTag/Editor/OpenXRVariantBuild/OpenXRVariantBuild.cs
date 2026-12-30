using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Profile;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEditor.XR.OpenXR.Features;
using Anaglyph.Editor;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>
	/// Builds a non-Quest Android headset APK from its own build profile. All Android headsets share the
	/// Android target and its OpenXR feature set, which build profiles don't carry, so the build turns Meta's
	/// features off and the headset's on, uses the headset's manifest, and restores Quest's afterwards.
	/// </summary>
	public static class OpenXRVariantBuild
	{
		private const string ManifestPath = "Assets/Plugins/Android/AndroidManifest.xml";
		private const string TemplateProfilePath = "Assets/Settings/Build Profiles/Meta Quest.asset";

		private static readonly string[] MetaOnlyAssemblies =
		{
			"Unity.XR.MetaOpenXR",
			"Unity.XR.OpenXR.Features.MetaQuestSupport",
		};

		private static readonly string[] MetaOnlyFeatures =
		{
			"Anaglyph.XR.PassthroughStylingFeature",
			"Anaglyph.XR.ControllerRenderModelFeature",
		};

		/// <summary>Name of the profile being built here, or null.</summary>
		public static string ProfileInProgress { get; private set; }

		public class Variant
		{
			public string ProfileName;
			public string ProfilePath;
			public string AndroidAppId;
			public string ManifestPath;
			/// <summary>Full type names of the OpenXR features this headset needs on.</summary>
			public string[] EnabledFeatures;
			/// <summary>Turns off a feature Quest has on, beyond Meta's own.</summary>
			public Func<OpenXRFeature, bool> AlsoDisable = _ => false;
			/// <summary>Headset-specific settings, applied after the features are switched.</summary>
			public Action<OpenXRFeature[]> Prepare = _ => { };
			/// <summary>Off for a headset whose app starts XR itself.</summary>
			public bool InitializeXROnStartup = true;
		}

		public static bool IsMetaOnly(OpenXRFeature feature) =>
			MetaOnlyAssemblies.Contains(feature.GetType().Assembly.GetName().Name) ||
			MetaOnlyFeatures.Contains(feature.GetType().FullName);

		/// <summary>Makes the Build buttons and ProfileBuild build this headset's profile through <see cref="Build"/>.</summary>
		public static void RegisterBuildButton(Variant variant) =>
			CustomProfileBuilds.Register(variant.ProfileName, (outputPath, options) => Build(variant, outputPath, options));

		public static BuildReport Build(Variant variant, string outputPath, BuildOptions options)
		{
			BuildProfile profile = EnsureProfile(variant);
			OpenXRSettings openXR = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
			if (openXR == null)
			{
				Debug.LogError($"[{nameof(OpenXRVariantBuild)}] no OpenXR settings for Android");
				return null;
			}

			OpenXRFeature[] features = openXR.GetFeatures<OpenXRFeature>();
			string[] missing = variant.EnabledFeatures.Where(name => features.All(feature => feature.GetType().FullName != name)).ToArray();
			if (missing.Length > 0)
			{
				Debug.LogError($"[{nameof(OpenXRVariantBuild)}] {variant.ProfileName} OpenXR features missing ({string.Join(", ", missing)}): is its package installed?");
				return null;
			}

			Dictionary<OpenXRFeature, bool> questFeatureStates = features.ToDictionary(feature => feature, feature => feature.enabled);
			List<OpenXRFeatureSetManager.FeatureSet> featureSets = OpenXRFeatureSetManager.FeatureSetsForBuildTarget(BuildTargetGroup.Android);
			Dictionary<OpenXRFeatureSetManager.FeatureSet, bool> questFeatureSetStates = featureSets.ToDictionary(set => set, set => set.isEnabled);
			byte[] questManifest = File.ReadAllBytes(ManifestPath);
			UnityEngine.XR.Management.XRGeneralSettings xrStartup =
				UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Android);
			bool questInitializesXROnStartup = xrStartup.InitManagerOnStart;
			try
			{
				xrStartup.InitManagerOnStart = variant.InitializeXROnStartup;
				EditorUtility.SetDirty(xrStartup);
				File.Copy(variant.ManifestPath, ManifestPath, true);
				AssetDatabase.ImportAsset(ManifestPath);
				ProfileInProgress = variant.ProfileName;

				// an enabled feature group silently keeps its required features from being turned off
				SetFeatureGroupsEnabled(featureSets, _ => false);
				foreach (OpenXRFeature feature in features)
				{
					if (IsMetaOnly(feature) || variant.AlsoDisable(feature)) feature.enabled = false;
					if (variant.EnabledFeatures.Contains(feature.GetType().FullName)) feature.enabled = true;
				}
				string[] stillMetaEnabled = features.Where(feature => feature.enabled && IsMetaOnly(feature)).Select(feature => feature.GetType().Name).ToArray();
				if (stillMetaEnabled.Length > 0)
				{
					Debug.LogError($"[{nameof(OpenXRVariantBuild)}] couldn't turn off Meta's OpenXR features ({string.Join(", ", stillMetaEnabled)})");
					return null;
				}
				variant.Prepare(features);
				AssetDatabase.SaveAssets();

				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
				return BuildPipeline.BuildPlayer(new BuildPlayerWithProfileOptions
				{
					buildProfile = profile,
					locationPathName = outputPath,
					options = options,
				});
			}
			finally
			{
				ProfileInProgress = null;
				xrStartup.InitManagerOnStart = questInitializesXROnStartup;
				EditorUtility.SetDirty(xrStartup);
				File.WriteAllBytes(ManifestPath, questManifest);
				AssetDatabase.ImportAsset(ManifestPath);
				SetFeatureGroupsEnabled(featureSets, set => questFeatureSetStates[set]);
				foreach ((OpenXRFeature feature, bool enabled) in questFeatureStates)
					if (feature != null) feature.enabled = enabled;
				EditorUtility.SetDirty(openXR);
				AssetDatabase.SaveAssets();
			}
		}

		private static void SetFeatureGroupsEnabled(List<OpenXRFeatureSetManager.FeatureSet> featureSets, Func<OpenXRFeatureSetManager.FeatureSet, bool> enabled)
		{
			foreach (OpenXRFeatureSetManager.FeatureSet set in featureSets) set.isEnabled = enabled(set);
			OpenXRFeatureSetManager.SetFeaturesFromEnabledFeatureSets(BuildTargetGroup.Android);
		}

		// a copy of the Meta Quest profile, under its own name and app id, signed with the debug key
		public static BuildProfile EnsureProfile(Variant variant)
		{
			if (!File.Exists(variant.ProfilePath))
			{
				if (!AssetDatabase.CopyAsset(TemplateProfilePath, variant.ProfilePath)) throw new InvalidOperationException($"couldn't copy {TemplateProfilePath}");
				string yaml = File.ReadAllText(variant.ProfilePath)
					.Replace("m_Name: Meta Quest", $"m_Name: {variant.ProfileName}")
					.Replace("Android: com.trev3d.lasertag'", $"Android: {variant.AndroidAppId}'")
					.Replace("androidUseCustomKeystore: 1", "androidUseCustomKeystore: 0");
				File.WriteAllText(variant.ProfilePath, yaml);
				AssetDatabase.ImportAsset(variant.ProfilePath, ImportAssetOptions.ForceUpdate);
			}

			return AssetDatabase.LoadAssetAtPath<BuildProfile>(variant.ProfilePath);
		}

		/// <summary>A headset profile builds only through <see cref="Build"/>: built any other way it would be a Quest app.</summary>
		public static void ThrowUnlessBuildingHere(string profileName)
		{
			BuildProfile active = BuildProfile.GetActiveBuildProfile();
			if (ProfileInProgress != profileName && active != null && active.name == profileName)
				throw new BuildFailedException($"Build the {profileName} profile with the Build button in Build Profiles");
		}
	}
}
