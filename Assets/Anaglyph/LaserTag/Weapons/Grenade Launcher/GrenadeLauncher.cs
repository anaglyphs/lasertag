using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode;
using Anaglyph.VariableObjects;
using Anaglyph.XR.Input;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;

namespace Anaglyph.LaserTag.Weapons.Grenades
{
	/// <summary>
	/// Lobs a few grenades per life. The rounds refill on respawn or when the player
	/// re-enters their friendly base.
	/// </summary>
	[RequireComponent(typeof(HandSubject))]
	public class GrenadeLauncher : MonoBehaviour, IWeapon
	{
		private HandSubject hand;

		[SerializeField] private GameObject grenadePrefab;
		[SerializeField] private Transform muzzle;
		[SerializeField] private WeaponVisual visual;
		public GameObject VisualObject => visual.gameObject;
		[SerializeField] private UnityEvent onFire = new();

		[SerializeField, Min(1)] private int roundsPerLife = 2;
		[SerializeField, Tooltip("Shown while that many rounds or more are left, one per round.")]
		private GameObject[] roundIndicators = { };
		[SerializeField] private BoolObject infiniteGrenadesSetting;

		// see Blaster: the trigger must fall below this before the next shot
		[SerializeField, Range(0, 1)] private float rearmThreshold = 0.2f;
		private InputControl heldTrigger;
		private bool fireRequested;
		private MuzzleWallCheck muzzleCheck;

		private MainPlayer player;

		public int Rounds => infiniteGrenadesSetting.Value
			? roundsPerLife
			: Mathf.Max(0, roundsPerLife - player.GrenadesSpent(hand.Current.Handedness));

		private void Awake()
		{
			TryGetComponent(out hand);
			muzzleCheck = new MuzzleWallCheck(muzzle);
		}

		private void Start()
		{
			player = MainPlayer.Instance;
			Subscribe();
		}

		private void Subscribe()
		{
			player.GrenadesRefilled += ShowRounds;
			infiniteGrenadesSetting.Changed += HandleInfiniteGrenadesChanged;
			ShowRounds();
		}

		private void OnEnable()
		{
			hand.Bind(nameof(OnFire), OnFire);
			if (didStart) Subscribe();
		}

		private void OnDisable()
		{
			hand.Unbind(nameof(OnFire), OnFire);
			if (heldTrigger?.device is Touchscreen) heldTrigger = null;
			fireRequested = false;
			if (!didStart) return;
			player.GrenadesRefilled -= ShowRounds;
			infiniteGrenadesSetting.Changed -= HandleInfiniteGrenadesChanged;
		}

		private void HandleInfiniteGrenadesChanged(bool infinite) => ShowRounds();

		private void ShowRounds()
		{
			int rounds = Rounds;
			for (int i = 0; i < roundIndicators.Length; i++)
				if (roundIndicators[i] != null)
					roundIndicators[i].SetActive(i < rounds);
		}

		public void OnFire(InputAction.CallbackContext context)
		{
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
			if (Rounds <= 0 || !player.CanFire || muzzleCheck.IsBlocked)
				return;

			NetworkObject n = NetworkObjectPool.Instance.GetNetworkObject(
				grenadePrefab, muzzle.position, muzzle.rotation);

			n.SpawnWithOwnership(NetworkManager.Singleton.LocalClientId);

			if (!infiniteGrenadesSetting.Value) player.SpendGrenade(hand.Current.Handedness);
			ShowRounds();
			visual.PlayFire();
			onFire.Invoke();
		}
	}
}
