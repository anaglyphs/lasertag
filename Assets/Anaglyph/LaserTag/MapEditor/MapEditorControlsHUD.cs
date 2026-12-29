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

		[Header("Touch Plus")]
		[SerializeField] private Mesh leftController;
		[SerializeField] private Mesh rightController;
		[SerializeField] private Material controllerOccluder;
		[SerializeField] private bool projectCameraFrames;

		// Meta XR Core v210 meshes use centimetres in OVRControllerPrefab space.
		private static readonly Matrix4x4 ModelToGrip = Matrix4x4.TRS(
			new Vector3(0, -0.03f, -0.04f), Quaternion.Euler(-60, 0, 0), Vector3.one).inverse
			* Matrix4x4.Scale(Vector3.one * 0.01f);

		[Header("Button surfaces · right grip space (metres)")]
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
		private IndicatorRenderer indicators;
		private ControllerProjection projection;
		private Color? projectionTint;
		private Label projectionDepth;
		private double? comparisonStart;
		private OVRPassthroughComparison comparison;
		private (Mesh mesh, bool split)[] comparisonCases;
		private int comparisonStep = -1;
		private string comparisonLabel;
		private string inactiveLabel;

		private void Awake()
		{
			if (HandheldAR.IsActive) gameObject.SetActive(false);
		}

		private void Start()
		{
			if (projectCameraFrames)
				projection = new ControllerProjection(FindFirstObjectByType<ARCameraManager>(), HeadPoseHistory.Instance,
					controllerOccluder);
			if (Application.platform == RuntimePlatform.Android &&
				(Debug.isDebugBuild || Application.identifier == "com.trev3d.lasertag.profiling"))
				projectionTint = new Color(1f, 0.45f, 0.45f);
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
			projectionDepth = HUDElement.Require<Label>(this, "projection-depth");

			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, false);
			MenuCopy.SetBinding(stickLabel, "text", "Map", "controls.callout.stick");
			MenuCopy.SetBinding(deleteLabel, "text", "Map", "maps.delete");
			MenuCopy.SetBinding(gripLabel, "text", "Map", "controls.callout.grab");
			SetMode(MapEditorTool.CurrentMode);
			MapEditorTool.ModeChanged += SetMode;
			if (projection != null) MainXRRig.Recentered += projection.Clear;
		}

		private void OnDisable()
		{
			if (!didStart) return;
			MapEditorTool.ModeChanged -= SetMode;
			StopDepthComparison();
			if (projection != null)
			{
				MainXRRig.Recentered -= projection.Clear;
				projection.Release();
			}
			HUDElement.SetDisplayed(controls, false);
			HUDElement.SetDisplayed(callouts, false);
		}

		private void OnApplicationPause(bool paused)
		{
			if (!paused || !didStart) return;
			StopDepthComparison();
			projection?.Release();
		}

		private void OnDestroy()
		{
			if (comparisonCases == null) return;
			foreach ((Mesh mesh, bool _) in comparisonCases) Destroy(mesh);
		}

		private void StopDepthComparison()
		{
			if (comparison == null) return;
			comparison.Dispose();
			comparison = null;
			comparisonStart = null;
			comparisonStep = -1;
			HUDElement.SetDisplayed(projectionDepth, false);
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
				StopDepthComparison();
				if (MapEditor.IsActive) projection?.Clear();
				else projection?.Release();
				HUDElement.SetDisplayed(controls, false);
				HUDElement.SetDisplayed(callouts, false);
				return;
			}

			const InputTrackingState pose = InputTrackingState.Position | InputTrackingState.Rotation;
			if (hand.PoseDevice is not TouchPlus controller || (hand.TrackingState & pose) != pose ||
				MountedPeripheral.IsMountedOn(hand.Handedness))
			{
				StopDepthComparison();
				projection?.Clear();
				HUDElement.SetDisplayed(callouts, false);
				HUDElement.SetDisplayed(controls, true);
				Pose beside = HandHUDPositioner.PoseBesideHand(hand, fallbackOffset * HandHUDPositioner.ControllerSide);
				transform.SetPositionAndRotation(beside.position, beside.rotation);
				return;
			}

			HUDElement.SetDisplayed(controls, false);
			if (projectionTint.HasValue && controller.primaryButton.isPressed)
			{
				if (comparison == null) projection?.Release();
				ShowDepthComparison();
				return;
			}

			StopDepthComparison();
			HUDElement.SetDisplayed(callouts, true);
			Pose panel = HandHUDPositioner.PoseBesideHand(hand, 0);
			transform.SetPositionAndRotation(panel.position, panel.rotation);
			DrawControls(hand, controller);
		}

		private void ShowDepthComparison()
		{
			// The last two grids straddle the Touch Plus model's 4,281 vertices.
			comparisonCases ??= new (Mesh, bool)[]
			{
				(CreateTriangle(false), false), (CreateGrid(1), false),
				(CreateTriangle(true), false), (CreateTriangle(true), true),
				(CreateGrid(4), false), (CreateGrid(16), false), (CreateGrid(64), false), (CreateGrid(65), false)
			};
			Transform head = MainXRRig.Camera.transform;
			HUDElement.SetDisplayed(callouts, false);
			HUDElement.SetDisplayed(projectionDepth, true);
			transform.SetPositionAndRotation(head.TransformPoint(0, 0.21f, 0.8f), head.rotation);
			comparison ??= new OVRPassthroughComparison();
			if (!comparison.TryPrepareLayer())
			{
				projectionDepth.text = comparison.Status;
				return;
			}

			const double secondsPerDepth = 2.0;
			comparisonStart ??= Time.unscaledTimeAsDouble;
			double elapsed = Time.unscaledTimeAsDouble - comparisonStart.Value;
			int step = (int)(elapsed / secondsPerDepth) % (comparisonCases.Length * 2);
			(Mesh mesh, bool split) = comparisonCases[step / 2];
			bool near = step % 2 == 0;
			float distance = near ? 0.3f : 2f;
			Vector3 center = head.localPosition + head.localRotation * Vector3.forward * distance;
			Matrix4x4 trackingFromMesh = Matrix4x4.TRS(center, head.localRotation, new Vector3(0.8f, 0.4f, 1) * distance);
			if (step != comparisonStep)
			{
				if (comparisonStep < 0 || step / 2 != comparisonStep / 2)
					comparison.SetGeometry(mesh, split, trackingFromMesh);
				comparisonStep = step;
				string depth = near ? "30 cm" : "2 m";
				uint triangles = mesh.GetIndexCount(0) / 3;
				string count = split ? $"{triangles} x 1 tri" : triangles == 1 ? "1 tri" : $"{triangles} tris";
				comparisonLabel = $"{depth}   {count}";
				inactiveLabel = comparisonLabel + "\nSPP inactive";
			}

			projectionDepth.text = comparison.Submit(trackingFromMesh, projectionTint.Value) ? comparisonLabel : inactiveLabel;
		}

		private static Mesh CreateTriangle(bool folded)
		{
			Vector3 left = new(-0.5f, -0.5f, 0);
			Vector3 top = new(0, 0.5f, 0);
			Vector3 right = new(0.5f, -0.5f, 0);
			if (!folded)
				return new Mesh { name = "SPP triangle", vertices = new[] { left, top, right }, triangles = new[] { 0, 1, 2 } };

			// The rim stays at the labeled depth. The common tip sits 20% closer to the viewer.
			return new Mesh
			{
				name = "SPP folded triangle",
				vertices = new[] { left, top, right, new Vector3(0, 0, -0.2f) },
				triangles = new[] { 0, 1, 3, 1, 2, 3, 2, 0, 3 }
			};
		}

		private static Mesh CreateGrid(int divisions)
		{
			int stride = divisions + 1;
			Vector3[] vertices = new Vector3[stride * stride];
			int[] indices = new int[divisions * divisions * 6];
			int index = 0;
			for (int y = 0; y <= divisions; y++)
			{
				for (int x = 0; x <= divisions; x++)
				{
					int corner = y * stride + x;
					vertices[corner] = new Vector3((float)x / divisions - 0.5f, (float)y / divisions - 0.5f, 0);
					if (x == divisions || y == divisions) continue;

					indices[index++] = corner;
					indices[index++] = corner + stride;
					indices[index++] = corner + 1;
					indices[index++] = corner + stride;
					indices[index++] = corner + stride + 1;
					indices[index++] = corner + 1;
				}
			}

			return new Mesh { name = $"SPP grid {divisions}x{divisions}", vertices = vertices, triangles = indices };
		}

		private void DrawControls(HandInput hand, TouchPlus controller)
		{
			Camera camera = MainXRRig.Camera;
			Quaternion gripRotation = camera.transform.parent.rotation * hand.Rotation;
			bool left = hand.Handedness == Handedness.Left;
			Matrix4x4 gripToWorld = Matrix4x4.TRS(transform.position, gripRotation, Vector3.one);
			Mesh model = left ? leftController : rightController;
			Material surface = projection != null
				? projection.Prepare(left, gripToWorld, ModelToGrip)
				: controllerOccluder;
			indicators ??= new IndicatorRenderer();
			indicators.DrawMesh(camera, model, surface,
				gripToWorld * ModelToGrip, Color.white, gameObject.layer);

			if (MapEditorTool.CurrentMode != MapEditorTool.Mode.Wall)
				Draw(stickLabel, thumbstick, thumbstickLift, controller.thumbstick.ReadValue().sqrMagnitude > 0.01f);
			Draw(deleteLabel, secondaryButton, secondaryButtonLift, controller.secondaryButton.isPressed);
			if (MapEditorTool.CurrentMode != MapEditorTool.Mode.Move)
				Draw(triggerLabel, trigger, triggerLift, controller.triggerPressed.isPressed);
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
