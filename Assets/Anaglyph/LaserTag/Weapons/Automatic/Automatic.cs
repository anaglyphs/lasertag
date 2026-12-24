using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;

namespace Anaglyph.LaserTag.Weapons.Automatic
{
	/// <summary>Fires repeated rounds from the held barrel while the trigger is down.</summary>
	[RequireComponent(typeof(HandSubject))]
	public class Automatic : MonoBehaviour, IBulletWeapon
	{
		private HandSubject hand;

		[SerializeField] private GameObject boltPrefab = null;
		[SerializeField] private Transform muzzle = null;
		public Transform Muzzle => muzzle;
		[FormerlySerializedAs("view")] [SerializeField] private WeaponVisual visual = null;
		public GameObject VisualObject => visual.gameObject;
		[SerializeField] private UnityEvent onFire = new();

		[SerializeField] private float fireFrequency = 0.1f;

		private bool triggerDown;
		private bool pressedSinceLastShot;
		private float nextShotTime;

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
			triggerDown = false;
			pressedSinceLastShot = false;
			visual.SetFiring(false);
		}

		public void OnFire(InputAction.CallbackContext context)
		{
			triggerDown = context.ReadValueAsButton();
			pressedSinceLastShot |= triggerDown;
		}

		// shots leave here, once the muzzle holds this frame's hand pose
		private void Update()
		{
			muzzleCheck.Track();
			if (!triggerDown && !pressedSinceLastShot)
			{
				visual.SetFiring(false);
				return;
			}

			if (Time.time < nextShotTime)
				return;

			pressedSinceLastShot = false;
			nextShotTime = Time.time + fireFrequency;
			visual.SetFiring(TryFire());
		}

		public void Fire()
		{
			TryFire();
		}

		private bool TryFire()
		{
			if (!MainPlayer.Instance.CanFire || muzzleCheck.IsBlocked)
				return false;

			bulletPool.Fire(boltPrefab, new Ray(muzzle.position, muzzle.forward));

			visual.PlayFire();
			onFire.Invoke();
			return true;
		}
	}
}
