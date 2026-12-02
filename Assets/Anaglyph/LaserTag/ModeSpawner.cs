using Anaglyph.XR.DepthKit.EnvScanning;
using UnityEngine;
using UnityEngine.Serialization;
using UnityEngine.XR;
using UnityEngine.XR.ARFoundation;

namespace Anaglyph.LaserTag
{
	[DefaultExecutionOrder(-10000)]
	public class ModeSpawner : MonoBehaviour
	{
		[FormerlySerializedAs("xrRig")] [SerializeField] private GameObject xrModePrefab;
		[FormerlySerializedAs("desktopRig")] [SerializeField] private GameObject desktopOperatorModePrefab;

		[SerializeField] private GameObject arFoundationSimulator;

		private void Awake()
		{
#if UNITY_EDITOR
			bool simulateXR = Editor.PlayModeDevice.SimulatesXR;
			Anaglyph.XR.HandheldAR.SimulatedInEditor = Editor.PlayModeDevice.IsPhone;
			CameraLessHeadset.SimulatedInEditor = Editor.PlayModeDevice.IsCameraLessHeadset;
			DepthPermissionController.SimulatedNoDepthInEditor = !Editor.PlayModeDevice.HasDepth;
#else
			bool simulateXR = false;
#endif
			bool handheld = Anaglyph.XR.HandheldAR.IsActive;
			bool usingXR = XRSettings.enabled || simulateXR || handheld;
			if (!usingXR && Application.isMobilePlatform)
				Debug.LogError("[ModeSpawner] no XR runtime started on this device: see the XR loader errors above (on phones, ARKit or ARCore may be missing from XR Plug-in Management)");
			GameObject g = Instantiate(usingXR ? xrModePrefab : desktopOperatorModePrefab);

			if (handheld)
			{
				// a phone's camera background would otherwise write the sensor's depth and hide everything on a real surface: DepthKit occludes
				foreach (AROcclusionManager occlusion in g.GetComponentsInChildren<AROcclusionManager>(true))
					occlusion.requestedOcclusionPreferenceMode = UnityEngine.XR.ARSubsystems.OcclusionPreferenceMode.NoOcclusion;
				// a phone's hands are the phone; the user's body stays behind it
				foreach (EnvScanArmMask armMask in g.GetComponentsInChildren<EnvScanArmMask>(true))
					armMask.gameObject.SetActive(false);
				foreach (EnvScanBodyMask bodyMask in g.GetComponentsInChildren<EnvScanBodyMask>(true))
					bodyMask.gameObject.SetActive(false);
				g.AddComponent<CameraMode>();
				g.AddComponent<Interface.HandheldScreenUI>();
				HandheldRendering.Apply();
			}

#if UNITY_EDITOR

			if (simulateXR && !XRSettings.enabled)
			{
				Instantiate(arFoundationSimulator);
				g.transform.position = Vector3.zero;
			}

#endif
		}
	}
}
