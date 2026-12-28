using System.IO;
using UnityEditor.Android;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>Enables Android debugging for the optimized Quest profiling build.</summary>
	public sealed class QuestProfilingBuild : IPostGenerateGradleAndroidProject
	{
		private const string PackageName = "com.trev3d.lasertag.profiling";
		private const string EnableDebugging =
			"if (android.defaultConfig.applicationId == '" + PackageName + "') { android.buildTypes.release.debuggable = true }";

		public int callbackOrder => 0;

		public void OnPostGenerateGradleAndroidProject(string unityLibraryPath)
		{
			string launcherPath = Path.Combine(unityLibraryPath, "..", "launcher", "build.gradle");
			string gradle = File.ReadAllText(launcherPath);
			if (!gradle.Contains(PackageName) || gradle.Contains(EnableDebugging)) return;

			// Gradle checks the actual package again when Unity reuses an exported project.
			File.AppendAllText(launcherPath, "\n" + EnableDebugging + "\n");
		}
	}
}
