using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace Anaglyph.LaserTag.Operator.Freecam
{
	[RequireComponent (typeof (Camera))]
	public class FreeCameraDriver : MonoBehaviour
	{
		[SerializeField] private new Camera camera;
		public float MaxFocusDistance = 20f;

		public float maxSafeDistanceFromOrigin = 100;

		public float orbitSpeed = 0.5f;
		public float zoomStep = 0.1f;
		public float moveSpeed = 1;

		public float minFollowDistance = 0.5f;
		public float maxInitialFollowDistance = 3.5f;
		public float followLerpSpeed = 8f;

		private Pose initialPose;

		private Vector3 focusPoint;
		private float FocusDepth => Mathf.Max(
			minFollowDistance,
			Vector3.Dot(focusPoint - transform.position, transform.forward));

		private Transform followTarget;
		private Vector3 followOffset;
		private bool hasReachedFollowTarget;
		private bool wasFollowingTarget;

		[SerializeField] private InputActionAsset inputActions;
		private InputActionMap actionMap;
		private InputAction pan;
		private InputAction orbit;
		private InputAction zoom;

		private InputSystemUIInputModule inputModule;

		public bool IsMovingCamera { get; private set; }
		public Vector3 FocusPoint => focusPoint;
		public Transform FollowTarget => followTarget;
		public event Action FollowCleared = delegate { };

		public void FocusOn(Transform target)
		{
			if (target == null)
			{
				ClearFollow();
				return;
			}

			followTarget = target;
			wasFollowingTarget = true;
			float distance = Mathf.Clamp(
				Vector3.Distance(transform.position, target.position),
				minFollowDistance,
				maxInitialFollowDistance);
			followOffset = -transform.forward * distance;
			hasReachedFollowTarget = false;
		}

		public void ClearFollow()
		{
			bool hadFollow = wasFollowingTarget || followTarget != null;
			followTarget = null;
			hasReachedFollowTarget = false;
			wasFollowingTarget = false;
			if (hadFollow)
				FollowCleared.Invoke();
		}

		private void OnEnable()
		{
			actionMap.Enable();
		}

		private void OnDisable()
		{
			actionMap.Disable();
		}

		private void Awake()
		{
			actionMap = inputActions.FindActionMap("Camera");

			pan = actionMap.FindAction("Pan");
			orbit = actionMap.FindAction("Orbit");
			zoom = actionMap.FindAction("Zoom");

			initialPose = new(transform.position, transform.rotation);
			focusPoint = transform.position + transform.forward * 2;

			inputModule = FindFirstObjectByType<InputSystemUIInputModule>();
		}

		private bool CheckPointerIsOverUI()
		{
			if (inputModule == null)
				return false;

			UnityEngine.EventSystems.RaycastResult lastInputModuleRaycast = inputModule.GetLastRaycastResult(0);
			return lastInputModuleRaycast.module && lastInputModuleRaycast.module.GetType() == typeof(GraphicRaycaster);
		}

		private Vector3 prevMousePos;
		private void Update()
		{
			if (wasFollowingTarget && followTarget == null)
				ClearFollow();

			HandlePointerInput();
			UpdateFollow();

			if (transform.position.magnitude > maxSafeDistanceFromOrigin)
			{
				ClearFollow();
				transform.SetPositionAndRotation(initialPose.position, initialPose.rotation);
				focusPoint = transform.position + transform.forward * 2;
			}
		}

		private void HandlePointerInput()
		{
			if (CheckPointerIsOverUI() || Mouse.current == null)
			{
				IsMovingCamera = false;
				return;
			}

			Vector3 mousePos = Mouse.current.position.ReadValue();

			if (!camera.pixelRect.Contains(mousePos))
			{
				IsMovingCamera = false;
				prevMousePos = mousePos;
				return;
			}

			Ray mouseRay = camera.ScreenPointToRay(mousePos);

			IsMovingCamera = pan.IsPressed() || orbit.IsPressed() || zoom.IsPressed();

			if (pan.IsPressed() && followTarget != null)
				ClearFollow();

			bool following = followTarget != null;

			if (!following && (pan.WasPressedThisFrame() || orbit.WasPressedThisFrame() || zoom.WasPerformedThisFrame()))
			{
				Ray ray = mouseRay;

				//if (Physics.Raycast(ray, out RaycastHit hit, MaxFocusDistance))
				//if (Physics.SphereCast(ray, sphereCastSize, out RaycastHit hit) && hit.distance > sphereCastSize)
				//	focusPoint = hit.point;
				if (Physics.Raycast(ray, out RaycastHit hit))
					focusPoint = hit.point;
				else
					focusPoint = transform.position + transform.forward * FocusDepth;
			}

			if (orbit.IsPressed())
			{
				Vector2 dir = orbit.ReadValue<Vector2>() * orbitSpeed;

				if (following)
				{
					Quaternion yaw = Quaternion.AngleAxis(dir.x, Vector3.up);
					followOffset = yaw * followOffset;
					transform.rotation = yaw * transform.rotation;

					Quaternion pitch = Quaternion.AngleAxis(-dir.y, transform.right);
					followOffset = pitch * followOffset;
					transform.rotation = pitch * transform.rotation;
				}
				else
				{
					Vector3 orbitPoint = focusPoint;

					transform.RotateAround(orbitPoint, Vector3.up, dir.x);
					transform.RotateAround(orbitPoint, transform.right, -dir.y);
				}
			}

			if (pan.IsPressed())
			{
				float panDepth = FocusDepth;
				Vector3 prevWorldPoint = camera.ScreenToWorldPoint(new Vector3(prevMousePos.x, prevMousePos.y, panDepth));
				Vector3 newWorldPoint = camera.ScreenToWorldPoint(new Vector3(mousePos.x, mousePos.y, panDepth));
				Vector3 disp = newWorldPoint - prevWorldPoint;

				camera.transform.position -= disp;
				focusPoint -= disp;
			}

			prevMousePos = mousePos;

			if (zoom.WasPerformedThisFrame())
			{
				float scroll = this.zoom.ReadValue<float>();

#if !UNITY_EDITOR && UNITY_WEBGL
				scroll /= 120f;
#endif

				if (following)
				{
					float currentDistance = followOffset.magnitude;
					float targetDistance = Mathf.Clamp(
						currentDistance * (1f - scroll * zoomStep),
						minFollowDistance,
						MaxFocusDistance);
					followOffset = followOffset.normalized * targetDistance;
				}
				else
				{
					Vector3 zoomDelta = mouseRay.direction * scroll * zoomStep * Vector3.Distance(focusPoint, transform.position);
					camera.transform.Translate(zoomDelta, Space.World);
				}
			}
		}

		private void UpdateFollow()
		{
			if (followTarget == null)
				return;

			focusPoint = followTarget.position;
			Vector3 desiredPosition = focusPoint + followOffset;

			if (!hasReachedFollowTarget)
			{
				float t = 1f - Mathf.Exp(-followLerpSpeed * Time.unscaledDeltaTime);
				transform.position = Vector3.Lerp(transform.position, desiredPosition, t);
				if (Vector3.SqrMagnitude(transform.position - desiredPosition) <= 0.0004f)
				{
					transform.position = desiredPosition;
					hasReachedFollowTarget = true;
				}
			}
			else
			{
				transform.position = desiredPosition;
			}
		}
	}
}
