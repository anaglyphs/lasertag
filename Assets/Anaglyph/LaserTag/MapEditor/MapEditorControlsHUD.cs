using Anaglyph.LaserTag.Interface.HUD;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.Rendering;
using Anaglyph.XR;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.XR;
using TouchPlus = UnityEngine.XR.OpenXR.Features.Interactions.MetaQuestTouchPlusControllerProfile.QuestTouchPlusController;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>Shows the active tool's controls beside the primary hand.</summary>
	public class MapEditorControlsHUD : MonoBehaviour
	{
		private static readonly Color ActiveColor = new Color32(255, 101, 61, 255);

		[SerializeField] private float fallbackOffset = 0.13f;

		// Meta XR Core v210 Touch Plus button surfaces, transformed from OVRControllerPrefab
		// by the inverse of OVRRuntimeController's grip offset. The left model mirrors X.
		[Header("Touch Plus · right grip space (metres)")]
		[SerializeField] private Vector3 thumbstick;
		[SerializeField] private Vector3 secondaryButton;
		[SerializeField] private Vector3 trigger;
		[SerializeField] private Vector3 grip;

		private VisualElement controls;
		private Label title;
		private Label bindings;
		private VisualElement callouts;
		private Label stickLabel;
		private Label deleteLabel;
		private Label triggerLabel;
		private Label gripLabel;
		private IndicatorRenderer lines;
		private readonly ButtonAnchor[] buttons = new ButtonAnchor[4];

		private struct ButtonAnchor
		{
			public Vector3 position;
			public Vector2 projected;
			public float projectionScale;
			public Vector2 side;
		}

		private void Awake()
		{
			if (HandheldAR.IsActive) gameObject.SetActive(false);
		}

		private void Start() => Bind();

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
			MenuCopy.SetBinding(stickLabel, "text", "Map", "controls.callout.stick");
			MenuCopy.SetBinding(deleteLabel, "text", "Map", "maps.delete");
			MenuCopy.SetBinding(gripLabel, "text", "Map", "controls.callout.grab");
			SetMode(MapEditorTool.CurrentMode);
			MapEditorTool.ModeChanged += SetMode;
		}

		private void OnDisable()
		{
			if (!didStart) return;
			MapEditorTool.ModeChanged -= SetMode;
			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, false);
		}

		private void SetMode(MapEditorTool.Mode mode)
		{
			string modeKey = mode switch
			{
				MapEditorTool.Mode.Move => "move",
				MapEditorTool.Mode.Place => "place",
				MapEditorTool.Mode.Wall => "wall",
				_ => throw new System.ArgumentOutOfRangeException()
			};
			MenuCopy.SetBinding(title, "text", "Map", $"controls.{modeKey}.title");
			MenuCopy.SetBinding(bindings, "text", "Map", $"controls.{modeKey}.bindings");

			bool wall = mode == MapEditorTool.Mode.Wall;
			HUDElement.SetDisplayed(stickLabel, !wall);
			HUDElement.SetDisplayed(triggerLabel, mode != MapEditorTool.Mode.Move);
			MenuCopy.SetBinding(triggerLabel, "text", "Map", wall ? "controls.callout.wall-trigger" : "controls.place.title");
		}

		private void LateUpdate()
		{
			MapEditorTool tool = MapEditor.IsActive ? MapEditorTool.DominantHand : null;
			HandInput hand = tool != null && tool.isActiveAndEnabled ? tool.Hand : null;
			if (hand == null || !hand.IsTracking || MainXRRig.Instance == null)
			{
				HUDElement.SetDisplayed(controls, false);
				HUDElement.SetDisplayed(callouts, false);
				return;
			}

			const InputTrackingState pose = InputTrackingState.Position | InputTrackingState.Rotation;
			if (hand.PoseDevice is not TouchPlus controller || (hand.TrackingState & pose) != pose ||
				MountedPeripheral.IsMountedOn(hand.Handedness))
			{
				HUDElement.SetDisplayed(callouts, false);
				HUDElement.SetDisplayed(controls, true);
				Pose beside = HandHUDPositioner.PoseBesideHand(hand, fallbackOffset * HandHUDPositioner.ControllerSide);
				transform.SetPositionAndRotation(beside.position, beside.rotation);
				return;
			}

			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, true);
			Pose panel = HandHUDPositioner.PoseBesideHand(hand, 0);
			transform.SetPositionAndRotation(panel.position, panel.rotation);
			DrawControls(hand, controller);
		}

		private void DrawControls(HandInput hand, TouchPlus controller)
		{
			Camera camera = MainXRRig.Camera;
			float distance = Mathf.Max(0.05f, Vector3.Distance(camera.transform.position, transform.position));
			Quaternion rotation = Quaternion.Inverse(transform.rotation) * camera.transform.parent.rotation * hand.Rotation;
			bool left = hand.Handedness == Handedness.Left;
			Vector2 min = Vector2.zero;
			Vector2 max = Vector2.zero;

			// Reserve space for every button so changing tools doesn't move the other labels.
			Project(0, thumbstick);
			Project(1, secondaryButton);
			Project(2, trigger);
			Project(3, grip);
			AssignSides();

			lines ??= new IndicatorRenderer();
			if (MapEditorTool.CurrentMode != MapEditorTool.Mode.Wall)
				Draw(0, stickLabel, controller.thumbstick.ReadValue().sqrMagnitude > 0.01f);
			Draw(1, deleteLabel, controller.secondaryButton.isPressed);
			if (MapEditorTool.CurrentMode != MapEditorTool.Mode.Move)
				Draw(2, triggerLabel, controller.triggerPressed.isPressed);
			Draw(3, gripLabel, controller.gripPressed.isPressed);

			void Project(int index, Vector3 offset)
			{
				if (left) offset.x = -offset.x;
				Vector3 point = rotation * offset;
				float scale = distance / Mathf.Max(0.05f, distance + point.z);
				Vector2 projected = (Vector2)point * scale;
				buttons[index].projectionScale = scale;
				buttons[index].position = point;
				buttons[index].projected = projected;
				min = Vector2.Min(min, projected);
				max = Vector2.Max(max, projected);
			}

			void Draw(int index, Label label, bool pressed)
			{
				label.style.color = pressed ? ActiveColor : Color.white;
				Vector2 size = label.layout.size;
				bool measured = size.x > 0 && size.y > 0;
				label.style.visibility = measured ? Visibility.Visible : Visibility.Hidden;
				if (!measured) return;

				ButtonAnchor button = buttons[index];
				Vector2 side = button.side;
				Vector2 edge = side.x + side.y > 0 ? max : min;
				float clearance = Vector2.Dot(edge - button.projected, side) + 0.025f;

				// Move parallel to the document at the button's own depth, preserving stereo alignment.
				Vector3 tip = button.position + (Vector3)side * (clearance / button.projectionScale);
				Vector3 origin = transform.position;
				lines.DrawLine(camera, origin + transform.rotation * tip, origin + transform.rotation * button.position,
					Color.white, pressed ? 3 : 2, depthTest: false, layer: gameObject.layer);

				// The world-space document has 100 pixels per local unit and inverts Y and Z.
				Vector3 pixels = tip * (100f / transform.lossyScale.x);
				Vector2 center = (Vector2)pixels + Vector2.Scale(side, size * 0.5f + Vector2.one * 8);
				label.style.translate = new Translate(center.x - size.x / 2, -center.y - size.y / 2, -pixels.z);
			}
		}

		private void AssignSides()
		{
			// Each pair can take the horizontal lines. The other two point up and down.
			float best = float.NegativeInfinity;
			(int left, int right, int top, int bottom) choice = default;
			Consider(0, 1, 2, 3);
			Consider(0, 2, 1, 3);
			Consider(0, 3, 1, 2);
			Consider(1, 2, 0, 3);
			Consider(1, 3, 0, 2);
			Consider(2, 3, 0, 1);
			buttons[choice.left].side = Vector2.left;
			buttons[choice.right].side = Vector2.right;
			buttons[choice.top].side = Vector2.up;
			buttons[choice.bottom].side = Vector2.down;

			void Consider(int left, int right, int top, int bottom)
			{
				if (buttons[left].projected.x > buttons[right].projected.x) (left, right) = (right, left);
				if (buttons[top].projected.y < buttons[bottom].projected.y) (top, bottom) = (bottom, top);
				if (Crosses(buttons[left], buttons[top], buttons[bottom], -1) ||
					Crosses(buttons[right], buttons[top], buttons[bottom], 1)) return;

				// Maximizing the span minimizes total line length. Keep the layout through small wrist tremors.
				float span = buttons[right].projected.x - buttons[left].projected.x
					+ buttons[top].projected.y - buttons[bottom].projected.y;
				if (buttons[left].side == Vector2.left && buttons[right].side == Vector2.right) span += 0.002f;
				if (span <= best) return;
				best = span;
				choice = (left, right, top, bottom);
			}
		}

		private static bool Crosses(ButtonAnchor horizontal, ButtonAnchor top, ButtonAnchor bottom, int direction)
		{
			ButtonAnchor vertical;
			if (horizontal.projected.y > top.projected.y) vertical = top;
			else if (horizontal.projected.y < bottom.projected.y) vertical = bottom;
			else return false;

			// Check both eyes, up to 40 mm each side of the head centre.
			float parallax = 0.04f * Mathf.Abs(horizontal.projectionScale - vertical.projectionScale);
			return direction * (horizontal.projected.x - vertical.projected.x) <= parallax;
		}
	}
}
