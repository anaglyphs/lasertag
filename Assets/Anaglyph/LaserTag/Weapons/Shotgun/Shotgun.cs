using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;

/// <summary>Fires a group of pellets around the barrel direction.</summary>
public class Shotgun : MonoBehaviour, IBulletWeapon
{
	private HandSubject hand;

	[SerializeField] private GameObject boltPrefab;
	[SerializeField] private Transform muzzle;
	public Transform Muzzle => muzzle;
	[SerializeField] private WeaponVisual visual;
	public GameObject VisualObject => visual.gameObject;
	[SerializeField] private UnityEvent onFire = new();

	[SerializeField] private int numBullets;
	[FormerlySerializedAs("angleSpread")] [SerializeField] private float bulletSpread;

	private static ushort nextGroupId;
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
		fireRequested = false;
	}

	public void OnFire(InputAction.CallbackContext context)
	{
		if (context.performed && context.ReadValueAsButton())
			fireRequested = true;
	}

	private void Update()
	{
		muzzleCheck.Track();
		// the muzzle holds this frame's hand pose by now
		if (!fireRequested) return;

		fireRequested = false;
		Fire();
	}

	public void Fire()
	{
		if (!MainPlayer.Instance.CanFire || muzzleCheck.IsBlocked)
			return;

		ushort groupId = nextGroupId++;

		for (int i = 0; i < numBullets; i++)
		{
			float r = Random.Range(0, Mathf.PI * 2);
			float s = Mathf.Sin(r);
			float c = Mathf.Cos(r);
			
			float spread = Random.Range(0, bulletSpread);
			
			Vector3 offs = (muzzle.up * s + muzzle.right * c) * spread;
			Vector3 v = muzzle.forward + offs;
			
			bulletPool.Fire(boltPrefab, new Ray(muzzle.position, v), groupId, (ushort)numBullets);
		}

		visual.PlayFire();
		onFire.Invoke();
	}
}
