#if QUEST_PSO_TRACE && UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace Anaglyph.LaserTag
{
	/// <summary>Records one Vulkan graphics state collection per run of the Quest trace build.</summary>
	public sealed class QuestGraphicsTrace : MonoBehaviour
	{
		private GraphicsStateCollection collection;
		private string path;
		private int savedStates;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Initialize()
		{
			GameObject recorder = new(nameof(QuestGraphicsTrace));
			DontDestroyOnLoad(recorder);
			recorder.AddComponent<QuestGraphicsTrace>();
		}

		private void Awake()
		{
			path = Path.Combine(Application.persistentDataPath, $"QuestVulkan-{DateTime.UtcNow:yyyyMMdd-HHmmss}.graphicsstate");
			collection = new GraphicsStateCollection();
			BeginTrace();
		}

		private void BeginTrace()
		{
			if (!collection.BeginTrace())
				Debug.LogError($"[{nameof(QuestGraphicsTrace)}] Could not start graphics state tracing.");
		}

		private void Start() => SaveInitialTrace().RunUntilCancelled();

		private async Awaitable SaveInitialTrace()
		{
			await Awaitable.WaitForSecondsAsync(5f, destroyCancellationToken);
			Save();
		}

		private void OnApplicationFocus(bool focused)
		{
			if (AppFocus.IsLoss(focused)) Save();
		}

		private void OnApplicationPause(bool paused)
		{
			if (paused) Save();
		}

		private void OnApplicationQuit() => Save(resume: false);

		private void Save(bool resume = true)
		{
			if (!collection.isTracing) return;

			collection.EndTrace();
			try
			{
				int states = collection.totalGraphicsStateCount;
				if (states == savedStates) return;
				if (!collection.SaveToFile(path))
				{
					Debug.LogError($"[{nameof(QuestGraphicsTrace)}] Could not save {path}");
					return;
				}

				savedStates = states;
				Debug.Log($"[{nameof(QuestGraphicsTrace)}] Saved {states} states for {collection.variantCount} variants to {path}");
			}
			finally
			{
				// Resuming on the same collection keeps the states captured before the system menu opened.
				if (resume) BeginTrace();
			}
		}
	}
}
#endif
