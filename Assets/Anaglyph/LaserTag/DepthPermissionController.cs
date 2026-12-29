using Anaglyph.Permissions;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;
using UnityEngine.XR.Management;

namespace Anaglyph.LaserTag
{
	/// <summary>
	/// Owns occlusion startup. The AROcclusionManager must be disabled in the prefab;
	/// enabling it starts the native depth provider immediately, before Start runs.
	/// Permission requests remain owned by the permission UI.
	/// </summary>
	[DisallowMultipleComponent]
	[RequireComponent(typeof(AROcclusionManager))]
	[DefaultExecutionOrder(-10001)]
	public sealed class DepthPermissionController : MonoBehaviour
	{
		private const float PermissionCheckInterval = 0.5f;

#if UNITY_EDITOR
		/// Never starts occlusion, as on a device without depth. Set from the device picked in the Lasertag Simulation Controls window.
		public static bool SimulatedNoDepthInEditor { get; set; }
#endif

		private AROcclusionManager occlusionManager;
		private bool paused;
		private bool focused = true;
		private bool permissionReady;
		private float nextPermissionCheck;

		private void Awake()
		{
			occlusionManager = GetComponent<AROcclusionManager>();
		}

		private void OnEnable()
		{
			// Wait until Update so rig/XR initialization can finish first.
			nextPermissionCheck = 0f;
		}

		private void Update()
		{
			if (paused || !focused || Time.unscaledTime < nextPermissionCheck)
				return;

			nextPermissionCheck = Time.unscaledTime + PermissionCheckInterval;
			bool ready = IsDepthReady();
			if (ready == permissionReady)
				return;

			permissionReady = ready;
			occlusionManager.enabled = ready;
		}

		private static bool IsDepthReady()
		{
#if UNITY_EDITOR
			if (SimulatedNoDepthInEditor) return false;
#endif
			XRLoader loader = XRGeneralSettings.Instance?.Manager?.activeLoader;
			XROcclusionSubsystem occlusion = loader?.GetLoadedSubsystem<XROcclusionSubsystem>();
			if (occlusion == null)
				return false;

			// a phone's AR runtime asks for its camera itself; a Quest's depth needs the scene permission
			if (Anaglyph.XR.HandheldAR.IsActive)
				return occlusion.subsystemDescriptor.environmentDepthImageSupported != Supported.Unsupported;

			PermissionAuthorization authorization = MetaPermissionChecks.CheckScene().authorization;

			// headsets and providers that define no scene permission need no depth extension check either
			if (authorization == PermissionAuthorization.NotRequired)
				return true;

			return authorization == PermissionAuthorization.Granted &&
			       MetaPermissionChecks.CheckEnvironmentDepth() == CapabilitySupport.Supported;
		}

		private void OnApplicationPause(bool pause)
		{
			paused = pause;
			StopOcclusion();
		}

		private void OnApplicationFocus(bool focus)
		{
			focused = AppFocus.Resolve(focus);
			// a headset losing or regaining focus restarts the provider on the next check;
			// an editor window changing focus is nothing
			if (AppFocus.Matters) StopOcclusion();
		}

		private void OnDisable()
		{
			// Clear enabled while the rig is inactive, so reactivation cannot
			// restart the provider before the next permission check.
			StopOcclusion();
		}

		private void StopOcclusion()
		{
			permissionReady = false;
			nextPermissionCheck = 0f;
			if (occlusionManager != null && occlusionManager.enabled)
				occlusionManager.enabled = false;
		}
	}
}
