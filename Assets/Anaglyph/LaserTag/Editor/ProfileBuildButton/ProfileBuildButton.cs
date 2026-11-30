using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build.Profile;
using UnityEditor.Build.Reporting;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>
	/// Sends the Build and Build And Run buttons to a build profile's own build method when it registered one,
	/// and to Unity's default build otherwise.
	/// </summary>
	[InitializeOnLoad]
	public static class ProfileBuildButton
	{
		/// <summary>Builds to the given path with the given options; null when it couldn't start.</summary>
		public delegate BuildReport ProfileBuildMethod(string outputPath, BuildOptions options);

		private static readonly Dictionary<string, ProfileBuildMethod> buildMethodsByProfileName = new();

		static ProfileBuildButton() => BuildPlayerWindow.RegisterBuildPlayerHandler(Build);

		public static void Register(string profileName, ProfileBuildMethod build) => buildMethodsByProfileName[profileName] = build;

		private static void Build(BuildPlayerOptions options)
		{
			BuildProfile active = BuildProfile.GetActiveBuildProfile();
			if (active == null || !buildMethodsByProfileName.TryGetValue(active.name, out ProfileBuildMethod build))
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
