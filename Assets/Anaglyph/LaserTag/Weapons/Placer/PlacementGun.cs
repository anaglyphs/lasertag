using Anaglyph.LaserTag.Placement;
using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode;
using Anaglyph.XR.Input;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;

namespace Anaglyph.LaserTag.Weapons.Placers
{
	/// <summary>
	/// Places copies of one networked prefab, for turrets, shields and the like. A hologram shows
	/// where it will go, tinted by whether it fits; the stick turns it on a floor, and the trigger
	/// places it. Charges refill on respawn or on entering a friendly base. It can instead repair
	/// while something it placed still stands: holding the trigger heals the structure it points at,
	/// less the farther away it is.
	/// </summary>
	[RequireComponent(typeof(HandSubject))]
	public class PlacementGun : MonoBehaviour, IWeapon
	{
		private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
		private const string HologramDepthPass = "SRPDefaultUnlit";
		private const string HologramColorPass = "UniversalForward";

		[Tooltip("A networked prefab with a Placeable, listed in the network object pool.")]
		[SerializeField] private Placeable placeablePrefab;

		[SerializeField] private Transform muzzle;
		[SerializeField] private WeaponVisual visual;
		public GameObject VisualObject => visual.gameObject;
		[SerializeField] private UnityEvent onPlace = new();

		[SerializeField, Min(0.1f)] private float maxRange = 6;
		[SerializeField] private float turnDegreesPerSecond = 180;

		[SerializeField, Min(1)] private int chargesPerLife = 1;
		[SerializeField] private ChargeRefill refill = ChargeRefill.OnRespawn;

		[Tooltip("How many this player's placed objects may stand at once; placing past it removes the " +
			"oldest. 0 for no limit.")]
		[SerializeField, Min(0)] private int maxStanding;
		[SerializeField, Tooltip("Shown while that many charges or more are left, one per charge.")]
		private GameObject[] chargeIndicators = { };

		[Tooltip("Replaces the hologram's materials and is tinted by whether the object fits; " +
			"without one the hologram keeps its own look and hides where it doesn't fit.")]
		[SerializeField] private Material hologramMaterial;
		[SerializeField] private Color fitsColor = new(0, 1, 1, 0.5f);
		[SerializeField] private Color doesNotFitColor = new(1, 0, 0, 0.5f);

		[SerializeField] private string turnInputBinding = "OnAxis";

		[Header("Repair")]
		[SerializeField] private bool repairsWhileStanding;
		[SerializeField, Min(0.1f)] private float repairRange = 4;
		[SerializeField, Min(0)] private float repairPerSecondUpClose = 60;
		[SerializeField, Min(0)] private float repairPerSecondAtRange = 10;
		[SerializeField, Min(0.05f)] private float secondsBetweenRepairs = 0.25f;
		[Tooltip("What the repair beam stops at.")]
		[SerializeField] private LayerMask repairBeamBlockers = Physics.DefaultRaycastLayers;
		[Tooltip("Shown from the muzzle to where the repair beam stops while the trigger is held.")]
		[SerializeField] private LineRenderer repairBeam;
		[SerializeField] private UnityEvent onRepair = new();
		private float nextRepair;

		// see Blaster: the trigger must fall below this before the next placement
		[SerializeField, Range(0, 1)] private float rearmThreshold = 0.2f;
		private InputControl heldTrigger;
		private bool placeRequested;

		private HandSubject hand;
		private GameObject hologram;
		private Material hologramMaterialInstance;
		private Material hologramDepthMaterial;
		private float turnInput;
		private float turnFromAimDirection;

		private bool fits;
		private Pose placementPose;

		private PlacementStock stock;
		private int shownCharges = -1;
		public int Charges => stock?.Charges ?? 0;

		private void Awake()
		{
			TryGetComponent(out hand);
			if (placeablePrefab != null) stock = PlacementStock.For(placeablePrefab, chargesPerLife, refill);
			ShowCharges();
			hologram = CreateHologram();
		}

		private void OnDestroy()
		{
			if (hologram != null) Destroy(hologram);
			if (hologramMaterialInstance != null) Destroy(hologramMaterialInstance);
			if (hologramDepthMaterial != null) Destroy(hologramDepthMaterial);
		}

		private void OnEnable()
		{
			hand.Bind(nameof(OnFire), OnFire);
			hand.Bind(turnInputBinding, OnTurn);
		}

		private void OnDisable()
		{
			hand.Unbind(nameof(OnFire), OnFire);
			hand.Unbind(turnInputBinding, OnTurn);
			placeRequested = false;
			turnInput = 0;
			fits = false;
			if (hologram != null) hologram.SetActive(false);
			if (repairBeam != null) repairBeam.enabled = false;
		}

		private void ShowCharges()
		{
			if (shownCharges == Charges) return;
			shownCharges = Charges;
			for (int i = 0; i < chargeIndicators.Length; i++)
				if (chargeIndicators[i] != null)
					chargeIndicators[i].SetActive(i < shownCharges);
		}

		public void OnFire(InputAction.CallbackContext context)
		{
			if (!context.performed || !context.ReadValueAsButton() || heldTrigger != null)
				return;

			heldTrigger = context.control;
			placeRequested = true;
		}

		private void OnTurn(InputAction.CallbackContext context)
		{
			Vector2 axis = context.ReadValue<Vector2>();
			turnInput = Mathf.Abs(axis.x) > Mathf.Abs(axis.y) ? axis.x : 0;
		}

		// the muzzle holds this frame's hand pose by now
		private void Update()
		{
			if (heldTrigger != null && heldTrigger.EvaluateMagnitude() < rearmThreshold)
				heldTrigger = null;

			ShowCharges();

			if (IsRepairing)
			{
				placeRequested = false;
				HideHologram();
				UpdateRepair();
				return;
			}

			if (repairBeam != null) repairBeam.enabled = false;
			turnFromAimDirection += turnInput * turnDegreesPerSecond * Time.deltaTime;
			UpdateHologram();

			if (placeRequested)
			{
				placeRequested = false;
				Place();
			}
		}

		private bool IsRepairing => repairsWhileStanding && stock != null && stock.HasStanding;

		private void HideHologram()
		{
			fits = false;
			if (hologram != null) hologram.SetActive(false);
		}

		private void UpdateRepair()
		{
			bool beaming = heldTrigger != null && MainPlayer.Instance != null && MainPlayer.Instance.CanFire;
			if (repairBeam != null) repairBeam.enabled = beaming;
			if (!beaming) return;

			bool hitSomething = Physics.Raycast(muzzle.position, muzzle.forward, out RaycastHit hit, repairRange,
				repairBeamBlockers, QueryTriggerInteraction.Ignore);

			if (repairBeam != null)
			{
				repairBeam.useWorldSpace = true;
				repairBeam.positionCount = 2;
				repairBeam.SetPosition(0, muzzle.position);
				repairBeam.SetPosition(1, hitSomething ? hit.point : muzzle.position + muzzle.forward * repairRange);
			}

			if (!hitSomething || Time.time < nextRepair) return;
			Structure structure = hit.collider.GetComponentInParent<Structure>();
			if (structure == null) return;

			float perSecond = Mathf.Lerp(repairPerSecondUpClose, repairPerSecondAtRange, hit.distance / repairRange);
			if (!structure.TryRepair(perSecond * secondsBetweenRepairs)) return;

			nextRepair = Time.time + secondsBetweenRepairs;
			onRepair.Invoke();
		}

		private bool CanPlace => Charges > 0 && MainPlayer.Instance != null && MainPlayer.Instance.CanFire;

		private void UpdateHologram()
		{
			fits = false;
			if (placeablePrefab == null) return;
			PlacementRules rules = placeablePrefab.Rules;
			RaycastHit aim = default;
			bool aimed = CanPlace && Physics.Raycast(muzzle.position, muzzle.forward, out aim, maxRange,
				rules.supportLayers | rules.blockingLayers, QueryTriggerInteraction.Ignore);

			if (!aimed)
			{
				if (hologram != null) hologram.SetActive(false);
				return;
			}

			PlacementVerdict verdict = PlacementFit.Evaluate(aim, AimYaw(aim.point), rules, out placementPose);
			fits = verdict == PlacementVerdict.Fits;

			if (hologram == null) return;
			hologram.SetActive(fits || hologramMaterialInstance != null);
			hologram.transform.SetPositionAndRotation(placementPose.position, placementPose.rotation);
			if (hologramMaterialInstance != null)
				hologramMaterialInstance.SetColor(BaseColorId, fits ? fitsColor : doesNotFitColor);
		}

		/// <summary>Faces away from the player, turned by the stick, so it keeps its heading as the aim sweeps.</summary>
		private float AimYaw(Vector3 target)
		{
			Vector3 away = Vector3.ProjectOnPlane(target - muzzle.position, Vector3.up);
			float yaw = away.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(away).eulerAngles.y : 0;
			return yaw + turnFromAimDirection;
		}

		public void Place()
		{
			if (!fits || !CanPlace)
				return;

			NetworkObject placed = NetworkObjectPool.Instance.GetNetworkObject(
				placeablePrefab.gameObject, placementPose.position, placementPose.rotation);

			placed.SpawnWithOwnership(NetworkManager.Singleton.LocalClientId);
			stock.Spend(placed, maxStanding);
			visual.PlayFire();
			onPlace.Invoke();
		}

		/// <summary>
		/// With a hologram material, the visuals are copied twice: one copy draws only depth, queued
		/// before the other, which adds color only on the nearest surface. Every part's depth then
		/// lands before any color, so separate meshes don't stack where they overlap either.
		/// </summary>
		private GameObject CreateHologram()
		{
			if (placeablePrefab == null || placeablePrefab.Visuals == null)
			{
				Debug.LogError($"'{name}' needs a placeable prefab with visuals to show where it places.", this);
				return null;
			}

			GameObject root = new($"{placeablePrefab.name} Hologram");
			root.SetActive(false);

			if (hologramMaterial == null)
			{
				AddHologramCopy(root.transform, null);
				return root;
			}

			hologramDepthMaterial = new Material(hologramMaterial);
			hologramDepthMaterial.SetShaderPassEnabled(HologramColorPass, false);
			hologramDepthMaterial.renderQueue = hologramMaterial.renderQueue - 1;

			hologramMaterialInstance = new Material(hologramMaterial);
			hologramMaterialInstance.SetShaderPassEnabled(HologramDepthPass, false);

			AddHologramCopy(root.transform, hologramDepthMaterial);
			AddHologramCopy(root.transform, hologramMaterialInstance);
			return root;
		}

		private void AddHologramCopy(Transform root, Material material)
		{
			GameObject copy = Instantiate(placeablePrefab.Visuals, root, false);

			// the gun's own aim ray must not land on its hologram
			foreach (Collider collider in copy.GetComponentsInChildren<Collider>(true))
				Destroy(collider);

			foreach (Renderer renderer in copy.GetComponentsInChildren<Renderer>(true))
			{
				renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
				if (material == null) continue;

				Material[] materials = new Material[renderer.sharedMaterials.Length];
				for (int i = 0; i < materials.Length; i++) materials[i] = material;
				renderer.sharedMaterials = materials;
			}
		}
	}
}
