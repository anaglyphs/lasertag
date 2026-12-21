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

		private int rounds;
		public int Rounds
		{
			get => rounds;
			private set
			{
				rounds = value;
				for (int i = 0; i < roundIndicators.Length; i++)
					if (roundIndicators[i] != null)
						roundIndicators[i].SetActive(i < rounds);
			}
		}

		private void Awake()
		{
			TryGetComponent(out hand);
			muzzleCheck = new MuzzleWallCheck(muzzle);
			Rounds = roundsPerLife;
			MainPlayer.Respawned += Refill;
			MainPlayer.FriendlyBaseChanged += OnFriendlyBaseChanged;
		}

		private void OnDestroy()
		{
			MainPlayer.Respawned -= Refill;
			MainPlayer.FriendlyBaseChanged -= OnFriendlyBaseChanged;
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

		private void Refill() => Rounds = roundsPerLife;

		private void OnFriendlyBaseChanged(bool inFriendlyBase)
		{
			if (inFriendlyBase)
				Rounds = roundsPerLife;
		}

		public void OnFire(InputAction.CallbackContext context)
		{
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
			bool infiniteGrenades = infiniteGrenadesSetting.Value;
			if ((Rounds <= 0 && !infiniteGrenades) || !MainPlayer.Instance.CanFire || muzzleCheck.IsBlocked)
				return;

			NetworkObject n = NetworkObjectPool.Instance.GetNetworkObject(
				grenadePrefab, muzzle.position, muzzle.rotation);

			n.SpawnWithOwnership(NetworkManager.Singleton.LocalClientId);

			Rounds = infiniteGrenades ? roundsPerLife : Rounds - 1;
			visual.PlayFire();
			onFire.Invoke();
		}
	}
}
