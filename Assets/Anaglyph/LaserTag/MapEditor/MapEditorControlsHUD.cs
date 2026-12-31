using Anaglyph.LaserTag.Interface.HUD;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.Rendering;
using Anaglyph.XR;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.XR;
using UnityEngine.XR.ARFoundation;
using TouchPlus = UnityEngine.XR.OpenXR.Features.Interactions.MetaQuestTouchPlusControllerProfile.QuestTouchPlusController;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>Shows the active tool's controls beside the primary hand.</summary>
	public class MapEditorControlsHUD : MonoBehaviour
	{
		private static readonly Color ActiveColor = new Color32(255, 101, 61, 255);

		[SerializeField] private float fallbackOffset = 0.13f;

		[SerializeField] private Material controllerOccluder;
		[SerializeField] private bool projectCameraFrames = true;

		[Header("Touch Plus button surfaces · right grip space (metres)")]
		[SerializeField] private Vector3 thumbstick;
		[SerializeField] private Vector3 secondaryButton;
		[SerializeField] private Vector3 trigger;
		[SerializeField] private Vector3 grip;

		[Header("Label offsets along button normals · right grip space (metres)")]
		[SerializeField] private Vector3 thumbstickLift;
		[SerializeField] private Vector3 secondaryButtonLift;
		[SerializeField] private Vector3 triggerLift;
		[SerializeField] private Vector3 gripLift;

		private VisualElement controls;
		private Label title;
		private Label bindings;
		private VisualElement callouts;
		private Label stickLabel;
		private Label deleteLabel;
		private Label triggerLabel;
		private Label gripLabel;
		private string stickKey;
		private string triggerKey;
		private string gripKey;
		private string fallbackKey;
		private IndicatorRenderer indicators;
		private ControllerProjection projection;

		private void Awake()
		{
			if (HandheldAR.IsActive) gameObject.SetActive(false);
		}

		private void Start()
		{
			projection = new ControllerProjection(FindFirstObjectByType<ARCameraManager>(), HeadPoseHistory.Instance,
				controllerOccluder);
			Bind();
		}

		private void OnEnable()
		{
			if (didStart) Bind();
		}

		private void Bind()
		{
			controls = HUDElement.Require<VisualElement>(this, "editor-controls-panel");
			title = HUDElement.Require<Label>(this, "controls-title");
			bindings = HUDElement.Require<Label>(this, "controls-bindings");
			callouts = HUDElement.Require<VisualElement>(this, "touch-plus-controls");
			stickLabel = HUDElement.Require<Label>(this, "stick-callout");
			deleteLabel = HUDElement.Require<Label>(this, "delete-callout");
			triggerLabel = HUDElement.Require<Label>(this, "trigger-callout");
			gripLabel = HUDElement.Require<Label>(this, "grip-callout");

			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, false);
			MenuCopy.SetBinding(deleteLabel, "text", "Map", "maps.delete");
			stickKey = triggerKey = gripKey = fallbackKey = string.Empty;
			MainXRRig.Recentered += projection.ResetPoseHistory;
		}

		private void OnDisable()
		{
			if (!didStart) return;
			MainXRRig.Recentered -= projection.ResetPoseHistory;
			projection.Release();
			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, false);
		}

		private void OnApplicationPause(bool paused)
		{
			if (paused && didStart) projection.Release();
		}

		private void UpdateFallback(MapEditorTool tool)
		{
			string key = tool.HoldingNode ? "node" : tool.IsGrabbing ? "carry" : MapEditorTool.CurrentMode switch
			{
				MapEditorTool.Mode.Place => "place",
				MapEditorTool.Mode.Wall => "wall",
				_ => "move"
			};
			if (fallbackKey == key) return;
			fallbackKey = key;
			MenuCopy.SetBinding(title, "text", "Map", tool.IsGrabbing ? "controls.move.title" : $"controls.{key}.title");
			MenuCopy.SetBinding(bindings, "text", "Map", $"controls.{key}.bindings");
		}

		private void UpdateCallouts(MapEditorTool tool)
		{
			string stick = tool.HoldingNode ? "controls.callout.distance"
				: tool.IsGrabbing ? "controls.callout.stick"
				: MapEditorTool.CurrentMode == MapEditorTool.Mode.Place ? "controls.callout.turn" : null;
			string action = tool.HoldingWithTrigger ? "controls.callout.release" : tool.Trigger switch
			{
				MapEditorTool.TriggerAction.Grab => "controls.callout.grab",
				MapEditorTool.TriggerAction.Place => "controls.place.title",
				MapEditorTool.TriggerAction.None when MapEditorTool.CurrentMode is MapEditorTool.Mode.Place or MapEditorTool.Mode.Wall
					=> "controls.place.title",
				MapEditorTool.TriggerAction.Draw => "controls.callout.draw",
				MapEditorTool.TriggerAction.Split => "controls.callout.split",
				MapEditorTool.TriggerAction.Join => "controls.callout.join",
				MapEditorTool.TriggerAction.Cancel => "controls.callout.cancel",
				_ => null
			};
			string gripAction = tool.HoldingWithTrigger ? null
				: tool.IsGrabbing ? "controls.callout.release" : "controls.callout.grab";
			SetCallout(stickLabel, ref stickKey, stick);
			SetCallout(triggerLabel, ref triggerKey, action);
			SetCallout(gripLabel, ref gripKey, gripAction);
			HUDElement.SetDisplayed(deleteLabel, !tool.IsGrabbing);
		}

		private static void SetCallout(Label label, ref string current, string key)
		{
			if (current == key) return;
			current = key;
			HUDElement.SetDisplayed(label, key != null);
			if (key != null) MenuCopy.SetBinding(label, "text", "Map", key);
		}

		private void LateUpdate()
		{
			MapEditorTool tool = MapEditor.IsActive ? MapEditorTool.DominantHand : null;
			HandInput hand = tool != null && tool.isActiveAndEnabled ? tool.Hand : null;
			if (hand == null || !hand.IsTracking || MainXRRig.Instance == null)
			{
				if (MapEditor.IsActive) projection.Clear();
				else projection.Release();
				HUDElement.SetDisplayed(controls, false);
				HUDElement.SetDisplayed(callouts, false);
				return;
			}

			const InputTrackingState pose = InputTrackingState.Position | InputTrackingState.Rotation;
			bool left = hand.Handedness == Handedness.Left;
			bool trackedController = hand.PoseDevice is UnityEngine.InputSystem.XR.XRController &&
			                         !hand.IsTrackedHand && (hand.TrackingState & pose) == pose &&
			                         !MountedPeripheral.IsMountedOn(hand.Handedness);
			Mesh model = trackedController ? ControllerRenderModelFeature.GetMesh(left) : null;
			TouchPlus controller = hand.PoseDevice as TouchPlus;
			bool showCallouts = model != null && controller != null;
			float panelOffset = showCallouts ? 0 : fallbackOffset * HandHUDPositioner.ControllerSide;
			Pose panel = HandHUDPositioner.PoseBesideHand(hand, panelOffset);
			transform.SetPositionAndRotation(panel.position, panel.rotation);
			HUDElement.SetDisplayed(controls, !showCallouts);
			HUDElement.SetDisplayed(callouts, showCallouts);
			if (!showCallouts) UpdateFallback(tool);
			if (model == null)
			{
				projection.Clear();
				return;
			}

			Camera camera = MainXRRig.Camera;
			Transform tracking = camera.transform.parent;
			Matrix4x4 gripToWorld = Matrix4x4.TRS(tracking.TransformPoint(hand.Position), tracking.rotation * hand.Rotation, Vector3.one);
			Material surface = projectCameraFrames
				? projection.Prepare(left, gripToWorld, model.bounds)
				: controllerOccluder;
			indicators ??= new IndicatorRenderer();
			indicators.DrawMesh(camera, model, surface, gripToWorld, Color.white, gameObject.layer);

			if (!showCallouts) return;
			UpdateCallouts(tool);
			if (stickKey != null)
				Draw(stickLabel, thumbstick, thumbstickLift, controller.thumbstick.ReadValue().sqrMagnitude > 0.01f);
			if (!tool.IsGrabbing)
				Draw(deleteLabel, secondaryButton, secondaryButtonLift, controller.secondaryButton.isPressed);
			if (triggerKey != null)
				Draw(triggerLabel, trigger, triggerLift, controller.triggerPressed.isPressed);
			if (gripKey != null)
				Draw(gripLabel, grip, gripLift, controller.gripPressed.isPressed);

			void Draw(Label label, Vector3 offset, Vector3 lift, bool pressed)
			{
				label.style.color = pressed ? ActiveColor : Color.white;
				Vector2 size = label.layout.size;
				bool measured = size.x > 0 && size.y > 0;
				label.style.visibility = measured ? Visibility.Visible : Visibility.Hidden;
				if (!measured) return;

				if (left)
				{
					offset.x = -offset.x;
					lift.x = -lift.x;
				}
				Vector3 button = gripToWorld.MultiplyPoint3x4(offset);
				Vector3 center = gripToWorld.MultiplyPoint3x4(offset + lift);

				// The world-space document has 100 pixels per local unit and inverts Y and Z.
				Vector3 pixels = transform.InverseTransformPoint(center) * 100f;
				label.style.translate = new Translate(pixels.x - size.x / 2, -pixels.y - size.y / 2, -pixels.z);

				// Stop at the text edge. Viewed end-on the whole line can be under the label.
				Vector3 span = transform.InverseTransformVector(center - button) * 100f;
				Vector2 margin = size * 0.5f + Vector2.one * 5;
				float reach = Mathf.Max(Mathf.Abs(span.x) / margin.x, Mathf.Abs(span.y) / margin.y);
				if (reach <= 1) return;
				Vector3 tip = Vector3.Lerp(center, button, 1 / reach);
				indicators.DrawLine(camera, button, tip, Color.white, pressed ? 3 : 2,
					depthTest: true, layer: gameObject.layer);
			}
		}
	}
}
