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
#endif
	}
}
