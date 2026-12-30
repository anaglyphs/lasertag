using Anaglyph.XR;
using Anaglyph.XR.Haptics;
using Anaglyph.XR.Input;
using StrikerLink.Unity.Runtime.HapticEngine;
using UnityEngine;
using UnityEngine.Serialization;
using UnityEngine.XR;

namespace Anaglyph.LaserTag.Weapons
{
	/// <summary>Plays weapon feedback on the active phone, controller or mounted peripheral.</summary>
	public class WeaponHaptics : MonoBehaviour
	{
		// matches the device StrikerInputDevice reads input from
		private const int StrikerDeviceIndex = 0;

		[SerializeField] private HandSubject hand;
		[FormerlySerializedAs("clip")] [SerializeField] private HapticClip controllerClip;
		[SerializeField] private HapticEffectAsset strikerClip;

		public void Play()
		{
			if (HandheldAR.IsActive)
			{
				controllerClip.PlayOnPhone();
				return;
			}

			if (hand.Current == null) return;

			Handedness handedness = hand.Current.Handedness;

			if (MountedPeripheral.IsMountedOn(handedness))
			{
				strikerClip.Fire(StrikerDeviceIndex);
				return;
			}

			controllerClip.PlayOnController(handedness == Handedness.Left ? XRNode.LeftHand : XRNode.RightHand);
		}
	}
}
