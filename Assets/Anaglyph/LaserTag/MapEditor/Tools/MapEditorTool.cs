using System;
using System.Collections.Generic;
using Anaglyph.Audio;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.XR;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Anaglyph.LaserTag.MapEditor.Tools
{
	/// <summary>
	/// The map editor's hand tool. One of these per hand, activated with the editor.
	///
	/// It has one mode at a time and the buttons mean whatever that mode says: the trigger places
	/// an object or carries the one it points at while held; the back button deletes an object.
	/// Objects are never placed on other objects. Mode is static because both hands share the
	/// palette selection.
	///
	/// On a phone the hand is the screen, aimed by its dot, and a finger is the trigger: a sideways
	/// swipe turns what is carried or about to be placed, and placing waits for a tap to lift.
	/// </summary>
	public class MapEditorTool : MonoBehaviour
	{
		public enum Mode
		{
			/// <summary>Grab and reposition what is already placed.</summary>
			Move,

			/// <summary>Place copies of the palette's selected object.</summary>
			Place
		}

		public static Mode CurrentMode { get; private set; }
		public static MapObject SelectedObject { get; private set; }
		public static event Action<Mode> ModeChanged = delegate { };

		private static readonly List<MapEditorTool> tools = new();

		/// <summary>The tool in the player's dominant hand; the other hand's tool only grabs and deletes.</summary>
		public static MapEditorTool DominantHand
		{
			get
			{
				foreach (MapEditorTool tool in tools)
					if (tool.Hand != null && tool.Hand.Handedness == Dominance.Hand)
						return tool;
				return null;
			}
		}

		// Statics persist across play sessions while domain reload is disabled.
		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			CurrentMode = Mode.Move;
			SelectedObject = null;
			ModeChanged = delegate { };
			tools.Clear();
		}

		/// <summary>
		/// Switches both hands to a mode. <paramref name="spawnObject"/> is what
		/// <see cref="Mode.Place"/> places, and is ignored by every other mode — so a mode and the
		/// thing it acts on can never disagree.
		/// </summary>
		public static void SetMode(Mode mode, MapObject spawnObject = null)
		{
			CurrentMode = mode;
			SelectedObject = mode == Mode.Place ? spawnObject : null;

			MapEditorTool[] tools = FindObjectsByType<MapEditorTool>(
				FindObjectsInactive.Include, FindObjectsSortMode.None);

			foreach (MapEditorTool tool in tools)
				tool.ApplyMode(mode, spawnObject);

			ModeChanged.Invoke(mode);
		}

		[SerializeField] private Color placeColor = Color.green;
		[SerializeField] private Color deleteColor = Color.red;
		[SerializeField] private Color moveColor = Color.white;

		[SerializeField] private string rotateInputBinding = "OnAxis";
		[SerializeField] private string moveInputBinding = "OnGrip";
		[SerializeField] private string deleteInputBinding = "OnBack";
		[SerializeField] private string placeInputBinding = "OnFire";

		[Tooltip("Played where an object is placed, grabbed or deleted")]
		[SerializeField] private AudioClip placeSound;
		[SerializeField] private AudioClip grabSound;
		[SerializeField] private AudioClip deleteSound;

		[SerializeField] private float rotationSpeed;
		[SerializeField] private float distanceSpeed;

		private MapObject currentSpawnObject;
		private GameObject previewObject;
		private float spawnTurnFromFacingUser;

		private MapObject grabbedObject;
		private Vector3 grabOffset;
		private float grabDistance;
		private float grabRotation;

		private float rotationDelta;
		private float distanceDelta;

		private const float ScreenWidthsPerFullTurn = 1;
		// a finger that travels farther than this is swiping, not tapping
		private const float TapTravelInches = 0.08f;
		private bool triggerIsHeld;
		private bool carryingWithTrigger;
		private float fingerTravelPixels;

		private static bool HandIsTheScreen => HandInput.FollowedCamera != null;

		[SerializeField] private HandSubject handSubject;
		public HandInput Hand => handSubject != null ? handSubject.Current : null;

		[SerializeField] private LineRenderer lineRenderer;

		private void Awake()
		{
			if (!handSubject)
				TryGetComponent(out handSubject);
			tools.Add(this);

			MapEditor.ActiveChanged += gameObject.SetActive;
			gameObject.SetActive(MapEditor.IsActive);

			lineRenderer.useWorldSpace = false;
		}

		private void Start()
		{
			handSubject.Bind(rotateInputBinding, OnRotateInput);
			handSubject.Bind(placeInputBinding, OnFireInput);
			handSubject.Bind(deleteInputBinding, OnBackInput);
			handSubject.Bind(moveInputBinding, OnGripInput);
		}

		private void OnDestroy()
		{
			tools.Remove(this);
			MapEditor.ActiveChanged -= gameObject.SetActive;
		}

		private void OnEnable()
		{
			Dominance.Changed += OnDominanceChanged;
		}

		private void OnDisable()
		{
			Dominance.Changed -= OnDominanceChanged;
			triggerIsHeld = false;
			carryingWithTrigger = false;

			if (previewObject != null)
				previewObject.SetActive(false);
		}

		private void OnDominanceChanged() => ApplyMode(CurrentMode, SelectedObject);

		/// <summary>Whatever the outgoing mode was holding is not the incoming one's to keep.</summary>
		private void ApplyMode(Mode mode, MapObject spawnObject)
		{
			SetSpawnObject(mode == Mode.Place ? spawnObject : null);
			TryLetGo();
		}

		public void SetSpawnObject(MapObject spawnObject)
		{
			if (Equals(spawnObject, currentSpawnObject))
				return;

			currentSpawnObject = spawnObject;

			if (previewObject)
				Destroy(previewObject);

			if (spawnObject != null) previewObject = InstantiateObjectAsPreview(spawnObject);
		}

		private Quaternion GetSpawnRotation(Vector3 spawnPosition)
		{
			Vector3 towardUser = Vector3.ProjectOnPlane(spawnPosition - transform.position, Vector3.up);
			float yawFacingUser = towardUser.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(towardUser).eulerAngles.y : 0;
			return Quaternion.Euler(0, yawFacingUser + spawnTurnFromFacingUser, 0);
		}

		// ------- map objects -------------------------------------

		/// <summary>Whether the ray is on a placed object: what <see cref="TryDelete"/> would remove.</summary>
		public bool IsAimingAtObject =>
			Raycast(out GameObject hitObject) && hitObject.GetComponentInParent<MapObject>() != null;

		public bool TryDelete()
		{
			if (!Raycast(out GameObject hitObj))
				return false;

			MapObject mapObj = hitObj.GetComponentInParent<MapObject>();
			if (mapObj == null) return false;
			Vector3 position = mapObj.transform.position;
			if (SpaceManager.Instance == null || !SpaceManager.Instance.Objects.RequestRemove(mapObj)) return false;
			PlaySound(deleteSound, position);
			return true;
		}

		public bool TryPlace()
		{
			if (!CheckCanPlace())
				return false;

			if (!Raycast(out RaycastHit hit) || IsMapObject(hit))
				return false;

			if (!SpawnMapObject(currentSpawnObject, hit.point, GetSpawnRotation(hit.point))) return false;
			PlaySound(placeSound, hit.point);
			return true;
		}

		public bool TryGrab()
		{
			// Moving an object records a new world pose, so it is held to the same rule as
			// placing one.
			if (SpaceManager.Instance != null && !SpaceManager.Instance.Objects.CanEdit)
				return false;

			if (!Raycast(out RaycastHit hit)) return false;

			grabbedObject = hit.collider.GetComponentInParent<MapObject>();
			if (grabbedObject == null || !grabbedObject.Movable) return false;

			grabbedObject.TryTakeOwnership();

			grabOffset = hit.point - grabbedObject.transform.position;
			grabDistance = hit.distance;
			grabRotation = grabbedObject.transform.eulerAngles.y;

			PlaySound(grabSound, hit.point);
			return true;
		}

		private static void PlaySound(AudioClip clip, Vector3 position)
		{
			if (clip != null) AudioPool.Play(clip, position);
		}

		public void TryLetGo()
		{
			if (grabbedObject != null)
			{
				SpaceManager.Instance?.Objects.CommitMove(grabbedObject);
				grabbedObject.ReleaseOwnership();
			}

			grabbedObject = null;
		}

		// Also drives the placement preview, so an edit the map manager would refuse shows as
		// nothing to place rather than as a press that does nothing.
		private bool CheckCanPlace()
		{
			return CurrentMode == Mode.Place && currentSpawnObject != null &&
				!handSubject.Current.InputBlocked &&
				this == DominantHand &&
				(SpaceManager.Instance == null || SpaceManager.Instance.Objects.CanEdit);
		}

		// ------- per-frame ---------------------------------------

		private void LateUpdate()
		{
			if (triggerIsHeld && HandIsTheScreen) TurnWithFingerSwipe();

			bool didHit = Raycast(out RaycastHit hit);
			float lineDist = UpdateObjectTools(didHit, hit, didHit ? hit.distance : 1f);

			// a ray from the screen's own camera is seen end-on: the screen's dot shows where it points
			lineRenderer.enabled = HandInput.FollowedCamera == null && !handSubject.Current.InputBlocked;
			lineRenderer.SetPosition(0, Vector3.zero);
			lineRenderer.SetPosition(1, Vector3.forward * lineDist);
		}

		private float UpdateObjectTools(bool didHit, RaycastHit hit, float lineDist)
		{
			if (grabbedObject != null)
			{
				if (previewObject != null)
					previewObject.SetActive(false);

				if (grabbedObject.CanManage())
				{
					Vector3 targetWorldPos = transform.position + transform.forward * grabDistance;
					Vector3 currentGrabWorldPos = grabbedObject.transform.position + grabOffset;
					grabbedObject.transform.position += targetWorldPos - currentGrabWorldPos;

					grabDistance += distanceDelta * Time.deltaTime * distanceSpeed;
					grabRotation += rotationDelta * Time.deltaTime * rotationSpeed;

					grabbedObject.transform.rotation = Quaternion.Euler(0, grabRotation, 0);

					lineDist = grabDistance;
				}
			}
			else if (previewObject != null)
			{
				spawnTurnFromFacingUser += rotationDelta * Time.deltaTime * rotationSpeed;

				previewObject.transform.position = hit.point;
				previewObject.transform.rotation = GetSpawnRotation(hit.point);
				previewObject.SetActive(didHit && !IsMapObject(hit) && CheckCanPlace());
			}

			return lineDist;
		}

		private void TurnWithFingerSwipe()
		{
			Touchscreen touchscreen = Touchscreen.current;
			if (touchscreen == null) return;
			float sidewaysPixels = touchscreen.primaryTouch.delta.ReadValue().x;
			fingerTravelPixels += Mathf.Abs(sidewaysPixels);
			if (!FingerHasSwiped) return;

			float degrees = -sidewaysPixels / (Screen.width * ScreenWidthsPerFullTurn) * 360f;
			if (grabbedObject != null) grabRotation += degrees;
			else spawnTurnFromFacingUser += degrees;
		}

		private bool FingerHasSwiped => fingerTravelPixels > TapTravelInches * (Screen.dpi > 0 ? Screen.dpi : 160);

		#region Input

		// pressed on an object, the trigger carries it until released. Elsewhere it places: at once from a
		// controller, and from a finger once it lifts without having swiped
		private void OnObjectTriggerInput(InputAction.CallbackContext context)
		{
			if (context.performed && grabbedObject == null)
			{
				triggerIsHeld = true;
				fingerTravelPixels = 0;
				carryingWithTrigger = TryGrab();
				if (!carryingWithTrigger && !HandIsTheScreen) TryPlace();
			}
			else if (context.canceled && triggerIsHeld)
			{
				triggerIsHeld = false;
				if (carryingWithTrigger) TryLetGo();
				else if (HandIsTheScreen && !FingerHasSwiped) TryPlace();
				carryingWithTrigger = false;
			}
		}

		private void OnFireInput(InputAction.CallbackContext context)
		{
			if (!isActiveAndEnabled || this != DominantHand) return;
			OnObjectTriggerInput(context);
		}

		private void OnBackInput(InputAction.CallbackContext context)
		{
			if (!isActiveAndEnabled || !context.performed) return;
			TryDelete();
		}

		private void OnGripInput(InputAction.CallbackContext context)
		{
			if (!isActiveAndEnabled)
				return;

			if (context.performed)
				TryGrab();
			else if (context.canceled && grabbedObject != null)
				TryLetGo();
		}

		private void OnRotateInput(InputAction.CallbackContext context)
		{
			Vector2 axis = context.ReadValue<Vector2>();

			rotationDelta = -axis.x;
			distanceDelta = axis.y;

			if (Mathf.Abs(axis.x) > Mathf.Abs(axis.y))
				distanceDelta = 0;
			else
				rotationDelta = 0;
		}

		#endregion


		#region Helpers

		private bool Raycast(out RaycastHit hit)
		{
			Ray ray = new(transform.position, transform.forward);

			return Physics.Raycast(ray, out hit);
		}

		private static bool IsMapObject(RaycastHit hit) =>
			hit.collider != null && hit.collider.GetComponentInParent<MapObject>() != null;

		private bool Raycast(out GameObject hitObject)
		{
			bool didHit = Raycast(out RaycastHit hit);

			hitObject = hit.collider?.gameObject;

			return didHit;
		}

		private static readonly Type[] blacklistedPreviewComponents =
		{
			typeof(MonoBehaviour), typeof(Animator), typeof(Collider), typeof(Rigidbody)
		};

		private static readonly Type[] whiteListedPreviewComponents =
		{
			typeof(TeamColorer), typeof(TeamOwner)
		};

		public static bool SpawnMapObject(MapObject prefab, Vector3 position,
			Quaternion rotation = default)
		{
			return SpaceManager.Instance != null &&
				SpaceManager.Instance.Objects.RequestPlace(prefab, position, rotation);
		}

		private static GameObject InstantiateObjectAsPreview(MapObject obj)
		{
			GameObject preview = Instantiate(obj.Visuals);
			return preview;
		}

		#endregion
	}
}
