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
		[SerializeField] private HandHUDPositioner positioner;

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
			positioner.Positioned += DrawControls;
		}

		private void OnDisable()
		{
			if (!didStart) return;
			MapEditorTool.ModeChanged -= SetMode;
			positioner.Positioned -= DrawControls;
			positioner.SetHand(null);
			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, false);
		}

		private void Update()
		{
			MapEditorTool tool = MapEditor.IsActive ? MapEditorTool.DominantHand : null;
			HandInput hand = tool != null && tool.isActiveAndEnabled ? tool.Hand : null;
			bool visible = hand != null && hand.IsTracking;
			positioner.SetHand(visible ? hand : null);
			if (visible) return;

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

		private void DrawControls(HandInput hand)
		{
			const InputTrackingState pose = InputTrackingState.Position | InputTrackingState.Rotation;
			if (hand.PoseDevice is not TouchPlus controller || (hand.TrackingState & pose) != pose ||
				MountedPeripheral.IsMountedOn(hand.Handedness))
			{
				HUDElement.SetDisplayed(callouts, false);
				HUDElement.SetDisplayed(controls, true);
				return;
			}

			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, true);
			bool left = hand.Handedness == Handedness.Left;
			callouts.EnableInClassList("left-hand", left);

			Camera camera = MainXRRig.Camera;
			Vector3 mirror = left ? new Vector3(-1, 1, 1) : Vector3.one;
			Matrix4x4 gripToWorld = camera.transform.parent.localToWorldMatrix *
				Matrix4x4.TRS(hand.Position, hand.Rotation, mirror);
			lines ??= new IndicatorRenderer();

			if (MapEditorTool.CurrentMode != MapEditorTool.Mode.Wall)
				Draw(stickLabel, thumbstick, controller.thumbstick.ReadValue().sqrMagnitude > 0.01f);
			Draw(deleteLabel, secondaryButton, controller.secondaryButton.isPressed);
			if (MapEditorTool.CurrentMode != MapEditorTool.Mode.Move)
				Draw(triggerLabel, trigger, controller.triggerPressed.isPressed);
			Draw(gripLabel, grip, controller.gripPressed.isPressed);

			void Draw(Label label, Vector3 offset, bool pressed)
			{
				Color signal = new Color32(255, 101, 61, 255);
				label.style.color = pressed ? signal : Color.white;
				if (!(label.layout.height > 0)) return;

				Vector2 edge = new(left ? -10 : label.layout.width + 10, label.layout.height / 2);
				// UI Toolkit's world transform ends in the UIDocument's local space.
				Vector3 start = transform.TransformPoint(label.worldTransform.MultiplyPoint3x4(edge));
				lines.DrawLine(camera, start, gripToWorld.MultiplyPoint3x4(offset), Color.white,
					pressed ? 3 : 2, depthTest: false, layer: gameObject.layer);
			}
		}
	}
}
