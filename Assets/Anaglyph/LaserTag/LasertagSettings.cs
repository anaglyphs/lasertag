using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Shaders;
using Anaglyph.VariableObjects;
using UnityEngine;

namespace Anaglyph.LaserTag
{
	/// <summary>Applies the local visual preferences to the player and the room.</summary>
	public class LasertagSettings : MonoBehaviour
	{
		[SerializeField] private BoolObject damagedRedVision;
		[SerializeField] private BoolObject lightEffects;

		internal static bool LightEffectsEnabled { get; private set; } = true;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => LightEffectsEnabled = true;

		private void Start() => Subscribe();

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			damagedRedVision.AddChangeListenerAndCheck(HandleDamageVision);
			lightEffects.AddChangeListenerAndCheck(HandleLightEffects);
		}

		private void OnDisable()
		{
			damagedRedVision.Changed -= HandleDamageVision;
			lightEffects.Changed -= HandleLightEffects;
		}

		private static void HandleDamageVision(bool enabled)
		{
			if (MainPlayer.Instance != null)
				MainPlayer.Instance.redDamagedVision = enabled;
		}

		private static void HandleLightEffects(bool enabled)
		{
			LightEffectsEnabled = enabled;
			DepthLightingRendererFeature.SetGloballyEnabled(enabled);
		}
	}
}
