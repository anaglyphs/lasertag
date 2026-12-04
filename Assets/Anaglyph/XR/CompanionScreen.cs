// The Spaces runtime assembly exists only on Android and in the editor
#if SNAPDRAGON_SPACES && UNITY_ANDROID && !UNITY_EDITOR
#define SPACES_ON_DEVICE
#endif
using UnityEngine;
#if SPACES_ON_DEVICE
using Qualcomm.Snapdragon.Spaces;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;
#endif

namespace Anaglyph.XR
{
	/// <summary>
	/// Whether the app also draws on a touchscreen beside the headset: the phone or compute unit that AR glasses
	/// plug into (Snapdragon Spaces Dual Render Fusion). Known once XR has started, and never changes after.
	/// </summary>
	public static class CompanionScreen
	{
		/// <summary>The editor plays as a headset with a touchscreen beside it; the Game view shows both.</summary>
		public static bool SimulatedInEditor { get; set; }

		public static bool IsActive
		{
			get
			{
				if (Application.isEditor) return SimulatedInEditor;
#if SPACES_ON_DEVICE
				return SpacesRuntime != null && SpacesRuntime.FusionSupportEnabled;
#else
				return false;
#endif
			}
		}

#if SPACES_ON_DEVICE
		private static BaseRuntimeFeature SpacesRuntime
		{
			get
			{
				OpenXRSettings settings = OpenXRSettings.Instance;
				BaseRuntimeFeature runtime = settings != null ? settings.GetFeature<BaseRuntimeFeature>() : null;
				return runtime != null && runtime.enabled ? runtime : null;
			}
		}

		// A Dual Render Fusion build may not have "Initialize XR on Startup" on (Spaces refuses to build it), so XR
		// is started here, at the same two points of startup where XR Management would have.
		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
		private static void InitializeXR()
		{
			if (!XRStartIsLeftToTheApp(out XRManagerSettings manager) || manager.activeLoader != null) return;
			manager.InitializeLoaderSync();
			if (manager.activeLoader == null)
				Debug.LogError($"[{nameof(CompanionScreen)}] XR did not start: are the glasses connected?");
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSplashScreen)]
		private static void StartXR()
		{
			if (!XRStartIsLeftToTheApp(out XRManagerSettings manager) || manager.activeLoader == null) return;
			manager.StartSubsystems();
			if (!IsActive) return;
			GameObject keeper = new("Companion Screen Glasses Display");
			Object.DontDestroyOnLoad(keeper);
			keeper.AddComponent<GlassesDisplayKeeper>();
			keeper.AddComponent<RuntimeScreenWindowHider>();
		}

		private static bool XRStartIsLeftToTheApp(out XRManagerSettings manager)
		{
			XRGeneralSettings general = XRGeneralSettings.Instance;
			manager = general != null ? general.Manager : null;
			return manager != null && !general.InitManagerOnStart && SpacesRuntime != null;
		}

		/// <summary>
		/// With the app's own window on the touchscreen, Spaces wants an empty activity of the app on the glasses'
		/// display for as long as the app is in front.
		/// </summary>
		private sealed class GlassesDisplayKeeper : MonoBehaviour
		{
			private const string SecondScreenActivity = "com.qualcomm.snapdragon.spaces.helpers.DRFEmptySecondScreenActivity";

			private void Start() => SetOnGlasses(true);
			private void OnApplicationPause(bool paused) => SetOnGlasses(!paused);
			private void OnDestroy() => SetOnGlasses(false);

			private static void SetOnGlasses(bool shown)
			{
				try
				{
					using AndroidJavaClass secondScreen = new(SecondScreenActivity);
					if (!shown)
					{
						secondScreen.CallStatic("FinishDRFEmptyActivity");
						return;
					}

					using AndroidJavaClass player = new("com.unity3d.player.UnityPlayer");
					using AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity");
					secondScreen.CallStatic("TryStartThisActivityOnSecondScreen", activity);
				}
				catch (System.Exception exception)
				{
					Debug.LogWarning($"[{nameof(CompanionScreen)}] glasses display activity: {exception.Message}");
				}
			}
		}

		/// <summary>
		/// With wireless glasses the Spaces runtime (Monado), which runs in the app's process, adds windows of its own to the
		/// touchscreen above the app's window, showing the eye buffer and taking every touch. They are made clear
		/// and untouchable rather than removed, so whatever the runtime draws into them keeps its surface. The
		/// runtime may add them at any time after XR starts, and again after a pause, so the windows are checked
		/// for as long as the app runs.
		/// </summary>
		private sealed class RuntimeScreenWindowHider : MonoBehaviour
		{
			private const float CheckInterval = 1;
			private const int FlagNotFocusable = 0x00000008;
			private const int FlagNotTouchable = 0x00000010;
			private const string RuntimeViewPackage = "org.freedesktop.monado.";

			private readonly System.Collections.Generic.HashSet<int> hiddenWindows = new();

			private void OnEnable() => InvokeRepeating(nameof(CheckWindows), 0, CheckInterval);
			private void OnDisable() => CancelInvoke(nameof(CheckWindows));

			private void CheckWindows()
			{
				try
				{
					using AndroidJavaClass player = new("com.unity3d.player.UnityPlayer");
					AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity");
					activity.Call("runOnUiThread", new JavaRunnable(() => HideRuntimeWindows(activity)));
				}
				catch (System.Exception exception)
				{
					Debug.LogWarning($"[{nameof(CompanionScreen)}] touchscreen windows: {exception.Message}");
					CancelInvoke(nameof(CheckWindows));
				}
			}

			// on the activity's UI thread
			private void HideRuntimeWindows(AndroidJavaObject activity)
			{
				try
				{
					using AndroidJavaClass globalClass = new("android.view.WindowManagerGlobal");
					using AndroidJavaObject global = globalClass.CallStatic<AndroidJavaObject>("getInstance");
					using AndroidJavaObject windowRoots = global.Get<AndroidJavaObject>("mViews");
					int count = windowRoots.Call<int>("size");
					for (int i = 0; i < count; i++)
					{
						AndroidJavaObject root = windowRoots.Call<AndroidJavaObject>("get", i);
						if (!IsRuntimeScreenWindow(root))
						{
							root.Dispose();
							continue;
						}

						// changed on the thread that owns the window, which may be the runtime's own
						root.Call<bool>("post", new JavaRunnable(() =>
						{
							using (root) MakeClearAndUntouchable(root);
						}));
					}
				}
				catch (System.Exception exception)
				{
					Debug.LogWarning($"[{nameof(CompanionScreen)}] touchscreen windows: {exception.Message}");
				}
				finally
				{
					activity.Dispose();
				}
			}

			// the Spaces runtime is built on Monado, whose window on the touchscreen is a MonadoView
			private static bool IsRuntimeScreenWindow(AndroidJavaObject root)
			{
				using AndroidJavaObject rootClass = root.Call<AndroidJavaObject>("getClass");
				if (!rootClass.Call<string>("getName").StartsWith(RuntimeViewPackage)) return false;
				using AndroidJavaObject display = root.Call<AndroidJavaObject>("getDisplay");
				return display != null && display.Call<int>("getDisplayId") == 0;
			}

			private void MakeClearAndUntouchable(AndroidJavaObject root)
			{
				try
				{
					using AndroidJavaObject layout = root.Call<AndroidJavaObject>("getLayoutParams");
					int flags = layout.Get<int>("flags");
					if (layout.Get<float>("alpha") == 0 && (flags & FlagNotTouchable) != 0) return;
					layout.Set("alpha", 0f);
					layout.Set("flags", flags | FlagNotTouchable | FlagNotFocusable);
					UpdateWindowLayout(root, layout);
					bool firstTime;
					lock (hiddenWindows) firstTime = hiddenWindows.Add(root.Call<int>("hashCode"));
					if (firstTime)
						Debug.Log($"[{nameof(CompanionScreen)}] cleared a Spaces runtime window from the touchscreen: {root.Call<AndroidJavaObject>("getClass").Call<string>("getName")}");
				}
				catch (System.Exception exception)
				{
					Debug.LogWarning($"[{nameof(CompanionScreen)}] touchscreen window: {exception.Message}");
				}
			}
		}

		// AndroidJavaObject looks methods up by the arguments' own classes, which finds no updateViewLayout for a
		// MonadoView, so this names the declared signature
		private static void UpdateWindowLayout(AndroidJavaObject root, AndroidJavaObject layout)
		{
			using AndroidJavaClass player = new("com.unity3d.player.UnityPlayer");
			using AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity");
			using AndroidJavaObject windowManager = activity.Call<AndroidJavaObject>("getWindowManager");
			using AndroidJavaClass viewManager = new("android.view.ViewManager");
			System.IntPtr method = AndroidJNI.GetMethodID(viewManager.GetRawClass(), "updateViewLayout",
				"(Landroid/view/View;Landroid/view/ViewGroup$LayoutParams;)V");
			if (method == System.IntPtr.Zero)
			{
				AndroidJNI.ExceptionClear();
				throw new System.MissingMethodException("android.view.ViewManager", "updateViewLayout");
			}
			AndroidJNI.CallVoidMethod(windowManager.GetRawObject(), method, new[]
			{
				new jvalue { l = root.GetRawObject() },
				new jvalue { l = layout.GetRawObject() },
			});
			System.IntPtr exception = AndroidJNI.ExceptionOccurred();
			if (exception == System.IntPtr.Zero) return;
			AndroidJNI.ExceptionClear();
			using AndroidJavaObject thrown = new(exception);
			throw new System.InvalidOperationException(thrown.Call<string>("toString"));
		}

		private sealed class JavaRunnable : AndroidJavaProxy
		{
			private readonly System.Action action;
			public JavaRunnable(System.Action action) : base("java.lang.Runnable") => this.action = action;
			public void run() => action();
		}
#endif
	}
}
