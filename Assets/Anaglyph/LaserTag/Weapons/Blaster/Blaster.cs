using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;

namespace Anaglyph.LaserTag.Weapons.Blaster
{
	/// <summary>Fires one round per trigger pull.</summary>
	[RequireComponent(typeof(HandSubject))]
	public class Blaster : MonoBehaviour, IBulletWeapon
	{
		private HandSubject hand;

		[SerializeField] private GameObject boltPrefab;
		[SerializeField] private Transform muzzle;
		public Transform Muzzle => muzzle;
		[SerializeField] private WeaponVisual visual;
		public GameObject VisualObject => visual.gameObject;
		[SerializeField] private UnityEvent onFire = new();

		// the trigger must fall below this before the next shot. The Press
		// interaction re-arms at 75% of its press point, so a slight
		// relax would otherwise fire again
		[SerializeField, Range(0, 1)] private float rearmThreshold = 0.2f;
		private InputControl heldTrigger;
		private bool fireRequested;

		private BulletPool bulletPool;
		private MuzzleWallCheck muzzleCheck;

		private void Start()
		{
			bulletPool = BulletPool.Instance;
		}

		private void Awake()
		{
			TryGetComponent(out hand);
			muzzleCheck = new MuzzleWallCheck(muzzle);
		}

		private void OnEnable()
		{
			hand.Bind(nameof(OnFire), OnFire);
		}

		private void OnDisable()
		{
			hand.Unbind(nameof(OnFire), OnFire);
			if (heldTrigger?.device is Touchscreen) heldTrigger = null;
			fireRequested = false;
		}

		public void OnFire(InputAction.CallbackContext context)
		{
			// A finger can lift and press again between updates.
			if (context.canceled && heldTrigger?.device is Touchscreen) heldTrigger = null;
			if (!context.performed || !context.ReadValueAsButton() || heldTrigger != null)
				return;

			heldTrigger = context.control;
			fireRequested = true;
		}

		private void Update()
		{
			muzzleCheck.Track();
			if (heldTrigger != null && heldTrigger.EvaluateMagnitude() < rearmThreshold)
				heldTrigger = null;

			// the muzzle holds this frame's hand pose by now
			if (fireRequested)
			{
				fireRequested = false;
				Fire();
			}
		}

		public void Fire()
		{
			if (!MainPlayer.Instance.CanFire || muzzleCheck.IsBlocked)
				return;

			bulletPool.Fire(boltPrefab, new Ray(muzzle.position, muzzle.forward));

			visual.PlayFire();
			onFire.Invoke();
		}
	}
}
