using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Anaglyph.LaserTag.Weapons
{
	public class WeaponPickupInteractor : MonoBehaviour
	{
		[SerializeField] private HandSubject handSubject;

		private const string TriggerAction = "OnFire";
		private const string GripAction = "OnGrip";

		private WeaponPickup hoveredPickup;

		private void OnEnable()
		{
			handSubject.Bind(TriggerAction, OnSelectInput);
			handSubject.Bind(GripAction, OnSelectInput);
		}

		private void OnDisable()
		{
			handSubject.Unbind(TriggerAction, OnSelectInput);
			handSubject.Unbind(GripAction, OnSelectInput);
			SetHovered(null);
		}

		private void OnSelectInput(InputAction.CallbackContext context)
		{
			if (!context.performed || hoveredPickup == null)
				return;

			if (!hoveredPickup.isActiveAndEnabled)
			{
				SetHovered(null);
				return;
			}

			WeaponSwitcher switcher = WeaponSwitcher.Instance;
			if (switcher == null || !switcher.WeaponsActive)
				return;

			TakeFrom(switcher, hoveredPickup);
		}

		private void TakeFrom(WeaponSwitcher switcher, WeaponPickup pickup)
		{
			if (switcher == null || handSubject.Current == null) return;
			if (switcher.SwitchWeapon(pickup.weaponPrefab, handSubject.Current.Handedness, pickup.ShownWeaponPose))
				pickup.NotifyTaken();
		}

		private void OnTriggerEnter(Collider other)
		{
			if (!other.CompareTag(WeaponPickup.Tag) || handSubject.Current == null || !HandInput.UsesHand(handSubject.Current.Handedness))
				return;

			if (!other.TryGetComponent(out WeaponPickup pickup))
				return;

			if (pickup.selectOnPress)
				SetHovered(pickup);
			else
				TakeFrom(WeaponSwitcher.Instance, pickup);
		}

		private void OnTriggerExit(Collider other)
		{
			if (hoveredPickup != null && other.gameObject == hoveredPickup.gameObject)
				SetHovered(null);
		}

		private void SetHovered(WeaponPickup pickup)
		{
			if (hoveredPickup == pickup)
				return;

			if (hoveredPickup != null)
				hoveredPickup.RemoveHoveringHand();

			hoveredPickup = pickup;

			if (hoveredPickup != null)
				hoveredPickup.AddHoveringHand();
		}
	}
}
