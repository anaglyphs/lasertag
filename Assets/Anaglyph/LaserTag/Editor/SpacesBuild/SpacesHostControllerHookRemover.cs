using System;
using System.IO;
using System.Linq;
using UnityEditor.Android;
using UnityEngine;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>
	/// Spaces runs a startup hook in every Android player that looks up its host-controller Java class, which
	/// only ships when Spaces' Gradle step adds SpacesActivities.aar (phone-tethered modes). In every other
	/// build the lookup throws ClassNotFoundException at launch, so the hook is dropped from those builds.
	/// </summary>
	internal class SpacesHostControllerHookRemover : IPostGenerateGradleAndroidProject
	{
		private const string HookClass = "SpacesRuntimeControllerStartController";
		private const string ControllerArchive = "SpacesActivities";

		// After Spaces' own Gradle step (order 0), which decides whether the controller archive ships
		public int callbackOrder => 1000;

		public void OnPostGenerateGradleAndroidProject(string unityLibraryPath)
		{
			string hooksPath = Path.Combine(unityLibraryPath, "src/main/assets/bin/Data/RuntimeInitializeOnLoads.json");
			if (!File.Exists(hooksPath) || ShipsControllerArchive(unityLibraryPath)) return;

			RuntimeInitializeHooks hooks = JsonUtility.FromJson<RuntimeInitializeHooks>(File.ReadAllText(hooksPath));
			int before = hooks.root.Length;
			hooks.root = hooks.root.Where(hook => hook.className != HookClass).ToArray();
			if (hooks.root.Length != before)
				File.WriteAllText(hooksPath, JsonUtility.ToJson(hooks));
		}

		private static bool ShipsControllerArchive(string unityLibraryPath)
		{
			string gradleRoot = Path.GetDirectoryName(unityLibraryPath.TrimEnd('/', '\\'));
			return Directory.EnumerateFiles(gradleRoot, "*.gradle", SearchOption.AllDirectories)
				.Concat(Directory.EnumerateFiles(gradleRoot, "*.gradle.kts", SearchOption.AllDirectories))
				.Where(file => !file.Contains($"{Path.DirectorySeparatorChar}build{Path.DirectorySeparatorChar}"))
				.Any(file => File.ReadAllText(file).Contains($"'{ControllerArchive}'"));
		}

		[Serializable]
		private class RuntimeInitializeHooks
		{
			public RuntimeInitializeHook[] root;
		}

		[Serializable]
		private class RuntimeInitializeHook
		{
			public string assemblyName;
			public string nameSpace;
			public string className;
			public string methodName;
			public int loadTypes;
			public bool isUnityClass;
		}
	}
}
