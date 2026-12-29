using System;
using System.Collections.Generic;
using Anaglyph.Audio;
using Anaglyph.LaserTag.Maps;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.LaserTag.Walls;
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
	///
	/// Walls are drawn one at a time with the trigger alone: one press picks where the wall starts and
	/// the next where it ends, each on a node or on ground that gets a new one. Pressing the start
	/// again cancels. A wall node is moved and deleted like an object, and a wall is deleted like one.
	/// </summary>
	public class MapEditorTool : MonoBehaviour
	{
		public enum Mode
		{
			/// <summary>Grab and reposition what is already placed.</summary>
			Move,

			/// <summary>Place copies of the palette's selected object.</summary>
			Place,

			/// <summary>Draw walls between nodes on the ground.</summary>
			Wall
		}

		public static Mode CurrentMode { get; private set; }
		public static MapObject SelectedObject { get; private set; }
		/// <summary>How tall <see cref="Mode.Wall"/> draws walls.</summary>
		public static float WallHeight { get; private set; } = MapWalls.DefaultHeight;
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
			WallHeight = MapWalls.DefaultHeight;
			ModeChanged = delegate { };
			tools.Clear();
		}

		/// <summary>
		/// Switches both hands to a mode. <paramref name="spawnObject"/> is what
		/// <see cref="Mode.Place"/> places and <paramref name="wallHeight"/> how tall <see cref="Mode.Wall"/>
		/// draws; each is ignored by every other mode — so a mode and the thing it acts on can never disagree.
		/// </summary>
		public static void SetMode(Mode mode, MapObject spawnObject = null, float wallHeight = MapWalls.DefaultHeight)
		{
			CurrentMode = mode;
			SelectedObject = mode == Mode.Place ? spawnObject : null;
			WallHeight = mode == Mode.Wall ? wallHeight : MapWalls.DefaultHeight;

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

		// a ray landing this near a node, along the ground, is on it
		private const float WallNodeSnapRadius = .2f;
		// how upright a surface must be to stand a wall on
		private const float MinGroundUpness = .7f;
		// a client's new node is missing from its map until the host's copy replaces it once more
		private const float WallTipGraceSeconds = 2f;
		// the node the wall being drawn starts from; 0 while none is
		private int wallTip;
		private float wallTipMissingSince = -1;
		private int grabbedWallNode;
		private Vector3? grabbedWallNodeAt;
		private readonly RaycastHit[] groundHits = new RaycastHit[16];

		private static MapWalls Walls => SpaceManager.Instance != null ? SpaceManager.Instance.Walls : null;

		[SerializeField] private HandSubject handSubject;
		public HandInput Hand => handSubject != null ? handSubject.Current : null;

		[SerializeField] private LineRenderer lineRenderer;
		[SerializeField, Min(0)] private float lineStartOffset = 0.15f;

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
			SpaceManager.MapChanged += ForgetWallWork;
		}

		private void OnDisable()
		{
			Dominance.Changed -= OnDominanceChanged;
			SpaceManager.MapChanged -= ForgetWallWork;
			triggerIsHeld = false;
			carryingWithTrigger = false;
			StopWall();
			LetGoOfWallNode();
			WallsView.Instance?.HidePreview();
			WallsView.Instance?.SetHover(this, 0);

			if (previewObject != null)
				previewObject.SetActive(false);
		}

		private void OnDominanceChanged() => ApplyMode(CurrentMode, SelectedObject);

		/// <summary>Whatever the outgoing mode was holding is not the incoming one's to keep.</summary>
		private void ApplyMode(Mode mode, MapObject spawnObject)
		{
			SetSpawnObject(mode == Mode.Place ? spawnObject : null);
			StopWall();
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

		/// <summary>Whether the ray is on a placed object or wall: what <see cref="TryDelete"/> would remove.</summary>
		public bool IsAimingAtObject => Raycast(out RaycastHit hit) && IsEditable(hit);

		public bool TryDelete()
		{
			if (!Raycast(out RaycastHit hit))
				return false;

			if (WallPiece.TryGet(hit.collider, out WallPiece piece))
				return TryDeleteWall(piece, hit.point);

			MapObject mapObj = hit.collider.GetComponentInParent<MapObject>();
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

			if (!Raycast(out RaycastHit hit) || IsEditable(hit))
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

			if (WallPiece.TryGet(hit.collider, out WallPiece piece))
			{
				if (!piece.IsNode) return false;
				grabbedWallNode = piece.Node;
				grabbedWallNodeAt = null;
				PlaySound(grabSound, hit.point);
				return true;
			}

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
			LetGoOfWallNode();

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

		// ------- walls -------------------------------------------

		private bool CheckCanDrawWalls() =>
			CurrentMode == Mode.Wall && Walls != null && Walls.CanEdit &&
			!handSubject.Current.InputBlocked && this == DominantHand;

		private enum WallAim { Nothing, Unplaceable, Ground, Node }

		/// <summary>
		/// What the ray offers a wall: an existing node (<paramref name="node"/> set), ground to place one on, or a
		/// surface that takes none, with <paramref name="position"/> on the ground below it.
		/// </summary>
		private WallAim AimForWall(out int node, out Vector3 position)
		{
			node = 0;
			position = default;
			if (Walls == null || !Raycast(out RaycastHit hit)) return WallAim.Nothing;

			if (WallPiece.TryGet(hit.collider, out WallPiece piece))
			{
				if (!piece.IsNode || !Walls.TryGetNode(piece.Node, out WallNode pointed)) return Unplaceable(hit, out position);
				node = pointed.id;
				position = pointed.position;
				return WallAim.Node;
			}

			if (IsEditable(hit) || Vector3.Dot(hit.normal, Vector3.up) < MinGroundUpness) return Unplaceable(hit, out position);

			if (Walls.TryFindNodeNear(hit.point, WallNodeSnapRadius, out WallNode near))
			{
				node = near.id;
				position = near.position;
				return WallAim.Node;
			}

			position = hit.point;
			return WallAim.Ground;
		}

		private WallAim Unplaceable(RaycastHit hit, out Vector3 position)
		{
			const float clearOfSurface = .05f;
			if (!TryRaycastGround(new Ray(hit.point + hit.normal * clearOfSurface, Vector3.down), out position))
				position = hit.point;
			return WallAim.Unplaceable;
		}

		private void OnWallTap()
		{
			if (!CheckCanDrawWalls()) return;
			if (AimForWall(out int node, out Vector3 position) is WallAim.Nothing or WallAim.Unplaceable) return;

			if (wallTip == 0)
			{
				if (node != 0)
				{
					wallTip = node;
					PlaySound(grabSound, position);
					return;
				}
				int started = MapWalls.NewNodeId();
				if (!Walls.RequestPlaceNode(started, position)) return;
				wallTip = started;
				PlaySound(placeSound, position);
				return;
			}

			if (node == wallTip)
			{
				StopWall();
				return;
			}

			if (node != 0)
			{
				if (Walls.RequestJoin(wallTip, node, WallHeight)) PlaySound(placeSound, position);
			}
			else
			{
				if (!Walls.RequestPlaceNode(MapWalls.NewNodeId(), position, wallTip, WallHeight)) return;
				PlaySound(placeSound, position);
			}
			StopWall();
		}

		// a wall that never got past its first node leaves nothing behind
		private void StopWall()
		{
			int tip = wallTip;
			wallTip = 0;
			wallTipMissingSince = -1;
			if (tip != 0 && Walls != null && Walls.TryGetNode(tip, out _) && !Walls.HasSegments(tip))
				Walls.RequestRemoveNode(tip);
		}

		// the map the work was on is gone, and nothing of it is this map's to change
		private void ForgetWallWork()
		{
			wallTip = 0;
			wallTipMissingSince = -1;
			grabbedWallNode = 0;
			grabbedWallNodeAt = null;
		}

		private bool TryDeleteWall(WallPiece piece, Vector3 at)
		{
			if (Walls == null) return false;
			bool removed = piece.IsNode ? Walls.RequestRemoveNode(piece.Node) : Walls.RequestRemoveSegment(piece.From, piece.To);
			if (removed) PlaySound(deleteSound, at);
			return removed;
		}

		private void LetGoOfWallNode()
		{
			if (grabbedWallNode != 0 && grabbedWallNodeAt.HasValue && Walls != null)
				Walls.RequestMoveNode(grabbedWallNode, grabbedWallNodeAt.Value);
			grabbedWallNode = 0;
			grabbedWallNodeAt = null;
		}

		private void CarryWallNode()
		{
			if (Walls == null || !Walls.TryGetNode(grabbedWallNode, out _))
			{
				grabbedWallNode = 0;
				grabbedWallNodeAt = null;
				return;
			}
			if (!TryRaycastGround(new Ray(transform.position, transform.forward), out Vector3 ground)) return;
			grabbedWallNodeAt = ground;
			Walls.PreviewMoveNode(grabbedWallNode, ground);
		}

		// the nearest upward surface along the ray that is neither a wall nor an object
		private bool TryRaycastGround(Ray ray, out Vector3 point)
		{
			point = default;
			int count = Physics.RaycastNonAlloc(ray, groundHits,
				Mathf.Infinity, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
			float nearest = float.PositiveInfinity;
			for (int i = 0; i < count; i++)
			{
				RaycastHit hit = groundHits[i];
				if (hit.distance >= nearest || IsEditable(hit) || Vector3.Dot(hit.normal, Vector3.up) < MinGroundUpness) continue;
				nearest = hit.distance;
				point = hit.point;
			}
			return nearest < float.PositiveInfinity;
		}

		private void UpdateWallPreview()
		{
			WallsView view = WallsView.Instance;
			if (view == null) return;

			if (wallTip != 0)
			{
				if (Walls != null && Walls.TryGetNode(wallTip, out _)) wallTipMissingSince = -1;
				else if (wallTipMissingSince < 0) wallTipMissingSince = Time.unscaledTime;
				else if (Time.unscaledTime - wallTipMissingSince > WallTipGraceSeconds) ForgetWallWork();
			}

			int node = 0;
			Vector3 at = default;
			WallAim aim = CheckCanDrawWalls() && grabbedWallNode == 0 && grabbedObject == null
				? AimForWall(out node, out at) : WallAim.Nothing;
			Vector3? from = wallTip != 0 && wallTip != node && Walls != null && Walls.TryGetNode(wallTip, out WallNode tip) ? tip.position : null;

			switch (aim)
			{
				case WallAim.Ground: view.ShowPreview(from, at, WallHeight); break;
				case WallAim.Node: view.ShowJoinPreview(from, at, WallHeight); break;
				case WallAim.Unplaceable: view.ShowInvalidPreview(at, WallHeight); break;
				default: view.HidePreview(); break;
			}
		}

		// the node a press would act on
		private int HoveredWallNode()
		{
			if (grabbedWallNode != 0) return grabbedWallNode;
			if (grabbedObject != null || Walls == null || !Walls.CanEdit || handSubject.Current.InputBlocked) return 0;
			if (CheckCanDrawWalls())
			{
				AimForWall(out int node, out _);
				return node;
			}
			return Raycast(out RaycastHit hit) && WallPiece.TryGet(hit.collider, out WallPiece piece) ? piece.Node : 0;
		}

		// ------- per-frame ---------------------------------------

		private void LateUpdate()
		{
			if (triggerIsHeld && HandIsTheScreen) TurnWithFingerSwipe();

			if (grabbedWallNode != 0) CarryWallNode();
			if (this == DominantHand) UpdateWallPreview();
			WallsView.Instance?.SetHover(this, HoveredWallNode());

			bool didHit = Raycast(out RaycastHit hit);
			float lineDist = UpdateObjectTools(didHit, hit, didHit ? hit.distance : 1f);

			// a ray from the screen's own camera is seen end-on: the screen's dot shows where it points
			lineRenderer.enabled = HandInput.FollowedCamera == null && !handSubject.Current.InputBlocked
				&& lineDist > lineStartOffset;
			if (!lineRenderer.enabled) return;

			lineRenderer.SetPosition(0, Vector3.forward * lineStartOffset);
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
				previewObject.SetActive(didHit && !IsEditable(hit) && CheckCanPlace());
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
			if (CurrentMode == Mode.Wall)
			{
				OnWallTriggerInput(context);
				return;
			}

			if (context.performed && grabbedObject == null && grabbedWallNode == 0)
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

		// a controller draws at once; a finger once it lifts without having swiped
		private void OnWallTriggerInput(InputAction.CallbackContext context)
		{
			if (context.performed)
			{
				triggerIsHeld = true;
				fingerTravelPixels = 0;
				if (!HandIsTheScreen) OnWallTap();
			}
			else if (context.canceled && triggerIsHeld)
			{
				triggerIsHeld = false;
				if (HandIsTheScreen && !FingerHasSwiped) OnWallTap();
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
			else if (context.canceled && (grabbedObject != null || grabbedWallNode != 0))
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

		/// <summary>A placed object or a piece of wall: nothing is placed on it.</summary>
		private static bool IsEditable(RaycastHit hit) =>
			hit.collider != null && (hit.collider.GetComponentInParent<MapObject>() != null || WallPiece.TryGet(hit.collider, out _));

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
