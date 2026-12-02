#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build.Profile;
using UnityEditor.Build.Reporting;

namespace Anaglyph.Editor
{
	/// <summary>
	/// Build profiles with their own build code. The Build and Build And Run buttons and
	/// <see cref="ProfileBuild"/> build a registered profile through its method, and any other profile as Unity does.
	/// </summary>
	[InitializeOnLoad]
	public static class CustomProfileBuilds
	{
		/// <summary>Builds to the given path with the given options; null when it couldn't start.</summary>
		public delegate BuildReport ProfileBuildMethod(string outputPath, BuildOptions options);

		private static readonly Dictionary<string, ProfileBuildMethod> buildMethodsByProfileName = new();

		static CustomProfileBuilds() => BuildPlayerWindow.RegisterBuildPlayerHandler(BuildFromButton);

		public static void Register(string profileName, ProfileBuildMethod build) => buildMethodsByProfileName[profileName] = build;

		public static bool TryGetBuildMethod(BuildProfile profile, out ProfileBuildMethod build)
		{
			build = null;
			return profile != null && buildMethodsByProfileName.TryGetValue(profile.name, out build);
		}

		private static void BuildFromButton(BuildPlayerOptions options)
		{
			BuildProfile active = BuildProfile.GetActiveBuildProfile();
			if (!TryGetBuildMethod(active, out ProfileBuildMethod build))
			{
				BuildPlayerWindow.DefaultBuildMethods.BuildPlayer(options);
				return;
			}

			BuildReport report = build(options.locationPathName, options.options);
			if (report == null) throw new BuildPlayerWindow.BuildMethodException($"{active.name} build didn't start: see the console");
			if (report.summary.result is BuildResult.Failed)
				throw new BuildPlayerWindow.BuildMethodException($"{active.name} build failed with {report.summary.totalErrors} errors");
		}
	}
}
#endif
