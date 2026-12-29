using Anaglyph.LaserTag.Interface.HUD;
using Anaglyph.LaserTag.MapEditor;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>
	/// Fits the shared player navigation to the touchscreen safe area. Camera and menu controls
	/// stay near the same thumb as the device rotates. Map tools dock below the placement reticle.
	/// Beside a headset (<see cref="BesideHeadset"/>) the screen carries the menu alone, always open.
	/// </summary>
	public sealed class HandheldScreenUI : MonoBehaviour
	{
		// Android's baseline density: a unit is a dp
		private const float UnitDpi = 160;
		// what a texture target (no screen to measure) is drawn at, like a 2x screen
		private const float TexturePixelsPerUnit = 2;
		private const float ControlSize = 48;
		private const float Margin = 8;
		private const float ActionGap = 8;
		// Android's gesture navigation strip isn't part of its safe area: the bottom keeps at least this clear of it
		private const float GestureEdge = 16;
		// the blaster sight's look: a white dot in a team-colored halo
		private const float ReticleSize = 10;
		private const float ReticleCoreSize = 4;
		// The map and start actions share a row above the tools, clear of the aiming reticle.
		private const float PaletteHeight = 116;
		// hides elements tagged .xr-only
		public const string TouchThemeResource = "LaserTagTouchTheme";
		// on each document's root, so a style sheet can tell the screen from the headset
		public const string TouchScreenUssClassName = "touch-screen";

		private MainMenuController menu;
		private PanelSettings screenPanel;

		/// <summary>
		/// The screen is beside a headset the player looks through, not the player's view: it carries the menu
		/// alone, always open, with no menu button, sight or camera mode. The HUD, the blaster and the map
		/// editor's tools stay in the headset. Set before Start.
		/// </summary>
		public bool BesideHeadset { get; private set; }

		/// <summary>The panel every screen document shares; a test may point it at a texture.</summary>
		public PanelSettings ScreenPanel => screenPanel;
		public MainMenuController Menu => menu;

		/// <summary>A test's safe area, in the pixels of the texture the panel draws into, as a notched phone reports it.</summary>
		public Rect? SafeAreaForTests { get; set; }

		/// <summary>A test's screen density for a texture target, pixels per unit, as Screen.dpi / 160 gives on a device.</summary>
		public float? PixelsPerUnitForTests { get; set; }

		[SerializeField] private UIDocument overlay;
		[SerializeField] private Camera companionBackground;
		[SerializeField] private CameraMode cameraMode;
		private VisualElement screenActions, reticle;
		private Button cameraButton;
		private Button deleteAimedObjectButton;
		private CameraModeScreen cameraScreen;
		private HandheldWeaponPicker weaponPicker;
		private readonly System.Collections.Generic.List<VisualElement> scoreRoots = new();
		private UIDocument menuDocument, hudDocument, editorDocument;
		private UIToolkitPanelXRSetup editorPanel;
		private VisualElement placedEditorRoot;
		private bool wasEditingObjects;
		private bool appliedGamePanelIsThePalette;
		private Rect appliedSafeArea;
		private Vector2 appliedPanelSize;
		private RenderTexture appliedTarget;
		private ScreenOrientation appliedOrientation;

		public void Activate(bool besideHeadset)
		{
			BesideHeadset = besideHeadset;
			cameraMode.gameObject.SetActive(!besideHeadset);
			companionBackground.gameObject.SetActive(besideHeadset && !Application.isEditor);
			enabled = true;
		}

		private void Start()
		{
			Anaglyph.XR.Input.HandInput.ScreenIsBesideHeadset = BesideHeadset;
			if (!BesideHeadset)
			{
				// the blaster is the phone itself: the hands follow its camera, and a tap fires
				Camera camera = Anaglyph.XR.MainXRRig.Camera;
				if (camera != null) Anaglyph.XR.Input.HandInput.FollowCamera(camera.transform);
				else Debug.LogError($"[{nameof(HandheldScreenUI)}] no camera for the hands to follow: taps will not fire");
			}
			Anaglyph.Menu.ActOnPress.ActsOnRelease = true;

			menu = GetComponentInChildren<MainMenuController>(true);
			if (menu == null)
			{
				Debug.LogError($"[{nameof(HandheldScreenUI)}] no main menu to put on the screen");
				enabled = false;
				return;
			}

			menuDocument = menu.GamePanel.GetComponent<UIDocument>();
			screenPanel = CreateScreenPanel(menuDocument.panelSettings);

			MoveToScreen(menuDocument);

			HUD.HUD hud = BesideHeadset ? null : GetComponentInChildren<HUD.HUD>(true);
			if (hud != null)
			{
				hudDocument = hud.GetComponent<UIDocument>();
				MoveToScreen(hudDocument);
			}

			BuildOverlay();
			Anaglyph.XR.Input.ScreenSpaceUIHit.SetScreen(overlay);
			menu.ShowOnScreen(BesideHeadset);
			menuDocument.rootVisualElement.EnableInClassList("companion-screen", BesideHeadset);
			MapEditor.MapEditor.ActiveChanged += HandleMapEditorActiveChanged;
			MapEditorTool.ModeChanged += HandleMapEditorModeChanged;
			ShowMenuUnlessEditingObjects();
			Anaglyph.MenuCopy.Changed += RefreshLabels;
			RefreshLabels();
			if (BesideHeadset) return;
			PutAwayControllerInterfaces();
			weaponPicker = new HandheldWeaponPicker(overlay.rootVisualElement,
				editorDocument != null && editorDocument.visualTreeAsset != null
					? editorDocument.visualTreeAsset.stylesheets
					: System.Array.Empty<StyleSheet>());
		}

		// a back swipe: rightward, mostly level, begun on the panel, and not one that drags a slider, scrollbar or text.
		// Begun on the view, a swipe is the player's own: it turns the object being placed.
		// Over a page that can go back, the page follows the finger; let go past a third of the way, or
		// flicked, it goes back. Elsewhere (a modal, a panel's first page) a quick swipe does the same as back
		private const float SwipeBackUnits = 70, SwipeBackSeconds = 0.6f, SwipeBackSlope = 0.6f;
		private const float DragDecideUnits = 10, DragCommitFraction = 0.35f, DragCommitSpeed = 500;
		private Vector2? swipeStart;
		private float swipeStartTime;
		private bool swipeStartedOnDraggable, swipeStartedOnPanel, swipeDecided;
		private Anaglyph.Menu.NavView draggingBack;

		private void Update()
		{
			if (menu == null) return;

			// Android's back button and back gesture arrive as Escape; iOS has no system back
			if (Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame)
			{
				if (IsFilming) cameraScreen.Back();
				else if (IsEditorShown) MapEditor.MapEditor.SetActive(false);
				else Back();
			}

			if (IsFilming || !menu.SessionVisible)
			{
				draggingBack?.EndDragBack(false);
				draggingBack = null;
				swipeStart = null;
				return;
			}

			Touchscreen touchscreen = Touchscreen.current;
			if (touchscreen == null) return;
			TouchControl touch = touchscreen.primaryTouch;
			if (touch.press.wasPressedThisFrame)
			{
				swipeStart = touch.position.ReadValue();
				swipeStartTime = Time.unscaledTime;
				VisualElement touched = Anaglyph.XR.Input.ScreenSpaceUIHit.PickedUnderPrimaryTouch();
				swipeStartedOnDraggable = IsDraggable(touched);
				swipeStartedOnPanel = IsOnShownPanel(touched);
				swipeDecided = false;
				return;
			}

			if (!swipeStart.HasValue) return;
			Vector2 moved = (touch.position.ReadValue() - swipeStart.Value) / PixelsPerUnit;

			if (touch.press.isPressed)
			{
				if (draggingBack != null) draggingBack.UpdateDragBack(moved.x / draggingBack.DragBackWidth);
				else if (!swipeDecided && !menu.GamePanelOnHand && swipeStartedOnPanel && !swipeStartedOnDraggable)
				{
					if (Mathf.Abs(moved.y) >= DragDecideUnits && Mathf.Abs(moved.y) > moved.x * SwipeBackSlope) swipeDecided = true;
					else if (moved.x >= DragDecideUnits)
					{
						swipeDecided = true;
						Anaglyph.Menu.NavView view = Anaglyph.Menu.NavView.InnermostThatCanGoBack(menuDocument.rootVisualElement);
						if (view != null && view.CanDragBack && view.BeginDragBack()) draggingBack = view;
					}
				}

				return;
			}

			float seconds = Mathf.Max(Time.unscaledTime - swipeStartTime, 0.01f);
			swipeStart = null;
			if (draggingBack != null)
			{
				bool commit = moved.x >= draggingBack.DragBackWidth * DragCommitFraction || moved.x / seconds >= DragCommitSpeed;
				draggingBack.EndDragBack(commit);
				draggingBack = null;
				return;
			}

			bool swipedBack = swipeStartedOnPanel && !swipeStartedOnDraggable && seconds <= SwipeBackSeconds &&
			                  moved.x >= SwipeBackUnits && Mathf.Abs(moved.y) <= moved.x * SwipeBackSlope;
			if (swipedBack) Back();
		}

		private bool IsFilming => !BesideHeadset && cameraMode.IsActive;

		private static bool IsEditingObjects => MapEditor.MapEditor.IsActive;

		private bool IsEditorShown => IsEditingObjects && !menu.IsVisible && !IsFilming;

		private bool GamePanelIsThePalette => menu.GamePanelOnHand && !menu.PaletteCoveredByAlert && menu.IsVisible && !IsFilming &&
			menu.Gate.Access == GateMenu.AccessState.Granted;

		private static bool IsAimingAtPlacedObject =>
			MapEditorTool.DominantHand is MapEditorTool tool && tool != null && tool.isActiveAndEnabled && tool.IsAimingAtObject;

		private bool IsOnShownPanel(VisualElement element)
		{
			VisualElement panel = menuDocument.rootVisualElement;
			for (VisualElement e = element; e != null; e = e.hierarchy.parent)
				if (e == panel) return true;
			return false;
		}

		private static bool IsDraggable(VisualElement element)
		{
			for (VisualElement e = element; e != null; e = e.hierarchy.parent)
				if (e is Anaglyph.Menu.DetentField or Slider or SliderInt or MinMaxSlider or Scroller or TextField) return true;
			return false;
		}

		// Nested pages take Back before the menu does.
		private void Back()
		{
			if (menu.IsVisible && menu.Gate.Access == GateMenu.AccessState.Password)
				menu.SetVisible(false);
			else if (menu.SessionVisible && !Anaglyph.Menu.NavView.TryGoBackIn(menuDocument.rootVisualElement))
				menu.SetVisible(false);
		}

		private void OnEnable()
		{
			if (didStart) Anaglyph.XR.Input.ScreenSpaceUIHit.SetScreen(overlay);
		}

		private void OnDisable()
		{
			if (didStart) Anaglyph.XR.Input.ScreenSpaceUIHit.ClearScreen(overlay);
		}

		private void OnDestroy()
		{
			if (!didStart) return;
			Anaglyph.XR.Input.HandInput.FollowCamera(null);
			Anaglyph.XR.Input.HandInput.ScreenIsBesideHeadset = false;
			Anaglyph.Menu.ActOnPress.ActsOnRelease = false;
			Anaglyph.MenuCopy.Changed -= RefreshLabels;
			MapEditor.MapEditor.ActiveChanged -= HandleMapEditorActiveChanged;
			MapEditorTool.ModeChanged -= HandleMapEditorModeChanged;
			MainPlayer.TeamChanged -= ColorReticle;
			cameraScreen?.Dispose();
			if (screenPanel != null) Destroy(screenPanel);
		}

		// the menus' own panel settings, laid flat on the screen
		private static PanelSettings CreateScreenPanel(PanelSettings template)
		{
			PanelSettings panel = Instantiate(template);
			panel.name = "Handheld Screen Panel";
			panel.renderMode = PanelRenderMode.ScreenSpaceOverlay;
			panel.scaleMode = PanelScaleMode.ConstantPixelSize;
			panel.targetTexture = null;
			panel.themeStyleSheet = Resources.Load<ThemeStyleSheet>(TouchThemeResource);
			return panel;
		}

		// a unit is a point on iOS and a dp on Android; Unity's iOS dpi comes from a device table newer phones aren't in
		private float PixelsPerUnit
		{
			get
			{
				if (screenPanel.targetTexture != null || Screen.dpi <= 0) return PixelsPerUnitForTests ?? TexturePixelsPerUnit;
#if UNITY_IOS && !UNITY_EDITOR
				return AnaglyphScreenScale();
#else
				return Screen.dpi / UnitDpi;
#endif
			}
		}

#if UNITY_IOS && !UNITY_EDITOR
		[System.Runtime.InteropServices.DllImport("__Internal")]
		private static extern float AnaglyphScreenScale();
#endif

		private void MoveToScreen(UIDocument document)
		{
			document.panelSettings = screenPanel;
			VisualElement root = document.rootVisualElement;
			if (root == null) return;
			root.style.position = Position.Absolute;
		}

		private void BuildOverlay()
		{
			overlay.panelSettings = screenPanel;
			overlay.gameObject.SetActive(true);

			VisualElement root = overlay.rootVisualElement;
			root.pickingMode = PickingMode.Ignore;
			root.style.position = Position.Absolute;
			root.style.left = root.style.right = root.style.top = root.style.bottom = 0;
			foreach (StyleSheet sheet in menuDocument.visualTreeAsset.stylesheets)
				root.styleSheets.Add(sheet);

			reticle = CenteredDot("handheld-reticle", ReticleSize);
			SetBorder(reticle, 1, new Color(0, 0, 0, 0.6f));
			VisualElement reticleCore = CenteredDot("handheld-reticle-core", ReticleCoreSize);
			reticleCore.style.backgroundColor = Color.white;
			reticle.Add(reticleCore);
			root.Add(reticle);
			MainPlayer.TeamChanged += ColorReticle;
			ColorReticle(MainPlayer.Instance != null ? MainPlayer.Instance.Team : (byte)0);

			screenActions = new VisualElement { name = "handheld-actions", pickingMode = PickingMode.Ignore };
			root.Add(screenActions);

			if (!BesideHeadset)
			{
				cameraButton = new Button(EnterCameraMode) { name = "handheld-camera" };
				screenActions.Add(cameraButton);
				cameraScreen = new CameraModeScreen(cameraMode, root);
			}

			// a controller deletes with a button of its own: a phone gets one on the screen
			deleteAimedObjectButton = new Button(() => MapEditorTool.DominantHand?.TryDelete()) { name = "handheld-delete-object" };
			deleteAimedObjectButton.AddToClassList("game-panel");
			deleteAimedObjectButton.AddToClassList("destructive");
			deleteAimedObjectButton.style.position = Position.Absolute;
			deleteAimedObjectButton.style.minWidth = deleteAimedObjectButton.style.minHeight = ControlSize;
			root.Add(deleteAimedObjectButton);

			if (BesideHeadset) return;
			VisualElement toggle = new() { name = "handheld-menu-toggle" };
			toggle.RegisterCallback<ClickEvent>(_ => menu.RequestMenuToggle());
			for (int i = 0; i < 3; i++)
			{
				VisualElement line = new() { pickingMode = PickingMode.Ignore };
				line.style.width = 20;
				line.style.height = 2;
				line.style.marginTop = line.style.marginBottom = 3;
				line.style.backgroundColor = Color.white;
				toggle.Add(line);
			}
			screenActions.Add(toggle);
		}

		private void HandleMapEditorActiveChanged(bool active) => ShowMenuUnlessEditingObjects();
		private void HandleMapEditorModeChanged(MapEditorTool.Mode mode) => ShowMenuUnlessEditingObjects();

		// editing objects with the editor's own palette, the menu gets out of the way, and is back when
		// editing ends, unless a match ended it. A game panel that is the palette stays
		private void ShowMenuUnlessEditingObjects()
		{
			bool editingObjects = IsEditingObjects && !menu.GamePanelOnHand;
			if (editingObjects && !wasEditingObjects) menu.SetVisible(false);
			else if (!editingObjects && wasEditingObjects && Matches.MatchReferee.State == Matches.MatchState.NotPlaying) menu.SetVisible(true);
			wasEditingObjects = editingObjects;
		}

		private void EnterCameraMode()
		{
			if (!cameraMode.CanEnter) return;
			Anaglyph.Menu.ControlActivatedEvent.Send(menuDocument.rootVisualElement);
			menu.SetVisible(false);
			cameraMode.SetActive(true);
		}

		private void RefreshLabels()
		{
			if (cameraButton != null) cameraButton.tooltip = Anaglyph.MenuCopy.Get("HUDMenu", "camera.tab");
			deleteAimedObjectButton.text = Anaglyph.MenuCopy.Get("Map", "maps.delete");
		}

		private void LateUpdate()
		{
			if (menu == null || overlay == null) return;

			if (!Mathf.Approximately(screenPanel.scale, PixelsPerUnit)) screenPanel.scale = PixelsPerUnit;

			bool menuShown = menu.IsVisible;
			bool granted = menu.Gate.Access == GateMenu.AccessState.Granted;
			bool filming = IsFilming;
			bool palette = GamePanelIsThePalette;
			bool editing = IsEditorShown || palette;
			bool showGameplay = !menuShown && !filming && !editing;
			bool canToggle = granted || menu.Gate.Access == GateMenu.AccessState.Password;
			Display(screenActions, !BesideHeadset && canToggle && !filming && !editing && !menu.PaletteCoveredByAlert);
			if (cameraButton != null) Display(cameraButton, granted && menuShown && cameraMode.CanEnter);
			Display(reticle, (!menuShown || palette) && !filming && !BesideHeadset);
			Display(deleteAimedObjectButton, palette && IsAimingAtPlacedObject);
			if (hudDocument != null && hudDocument.rootVisualElement != null) Display(hudDocument.rootVisualElement, showGameplay);
			foreach (VisualElement score in scoreRoots) Display(score, showGameplay);
			if (editorPanel != null) editorPanel.SetVisible(IsEditorShown);
			if (filming) cameraScreen.RefreshTime();
			weaponPicker?.Refresh(granted && showGameplay);
			IPanel panel = overlay.rootVisualElement.panel;
			Vector2 panelSize = panel != null ? panel.visualTree.layout.size : Vector2.zero;
			Rect safeArea = SafeAreaPixels;
			ScreenOrientation orientation = Orientation(panelSize);
			// the editor's document builds a new tree each time the editor opens
			VisualElement editorRoot = editorDocument != null ? editorDocument.rootVisualElement : null;
			if (panelSize.x <= 0 || safeArea == appliedSafeArea && panelSize == appliedPanelSize && screenPanel.targetTexture == appliedTarget &&
			    orientation == appliedOrientation && editorRoot == placedEditorRoot && palette == appliedGamePanelIsThePalette) return;
			appliedGamePanelIsThePalette = palette;
			placedEditorRoot = editorRoot;
			appliedOrientation = orientation;
			appliedSafeArea = safeArea;
			appliedPanelSize = panelSize;
			appliedTarget = screenPanel.targetTexture;
			Layout(panel, panelSize);
		}

		// the safe area in pixels, bottom-left origin as Screen.safeArea gives it, of whatever the panel draws into
		private Rect SafeAreaPixels
		{
			get
			{
				RenderTexture target = screenPanel.targetTexture;
				if (target == null) return Screen.safeArea;
				return SafeAreaForTests ?? new Rect(0, 0, target.width, target.height);
			}
		}

		// insets of the safe area, in panel units
		private (float left, float top, float right, float bottom) SafeInsets(Vector2 panelSize)
		{
			Rect safe = SafeAreaPixels;
			RenderTexture target = screenPanel.targetTexture;
			float pixelWidth = target != null ? target.width : Screen.width, pixelHeight = target != null ? target.height : Screen.height;
			float unitsPerPixelX = panelSize.x / pixelWidth, unitsPerPixelY = panelSize.y / pixelHeight;
			return (safe.xMin * unitsPerPixelX, (pixelHeight - safe.yMax) * unitsPerPixelY,
				(pixelWidth - safe.xMax) * unitsPerPixelX, safe.yMin * unitsPerPixelY);
		}

		// how the screen is turned; a texture target is taken as a phone turned left when wider than tall
		private ScreenOrientation Orientation(Vector2 panelSize) =>
			screenPanel.targetTexture == null && Screen.orientation is ScreenOrientation.Portrait or ScreenOrientation.PortraitUpsideDown
				or ScreenOrientation.LandscapeLeft or ScreenOrientation.LandscapeRight
				? Screen.orientation
				: panelSize.x > panelSize.y ? ScreenOrientation.LandscapeLeft : ScreenOrientation.Portrait;

		private void Layout(IPanel panel, Vector2 panelSize)
		{
			(float left, float top, float right, float bottom) = SafeInsets(panelSize);
			bottom = Mathf.Max(bottom, GestureEdge);
			if (hudDocument != null) FitDesignSize(hudDocument, panelSize, left, top, right, bottom);

			// Keep camera and menu on the physical bottom edge of the phone.
			ScreenOrientation orientation = Orientation(panelSize);
			bool alongSide = orientation is ScreenOrientation.LandscapeLeft or ScreenOrientation.LandscapeRight;
			screenActions.style.flexDirection = orientation switch
			{
				ScreenOrientation.LandscapeLeft => FlexDirection.ColumnReverse,
				ScreenOrientation.LandscapeRight => FlexDirection.Column,
				ScreenOrientation.PortraitUpsideDown => FlexDirection.RowReverse,
				_ => FlexDirection.Row,
			};
			screenActions.style.left = orientation == ScreenOrientation.LandscapeLeft ? StyleKeyword.Auto : left + Margin;
			screenActions.style.right = orientation == ScreenOrientation.LandscapeRight ? StyleKeyword.Auto : right + Margin;
			screenActions.style.top = orientation == ScreenOrientation.Portrait ? StyleKeyword.Auto : top + Margin;
			screenActions.style.bottom = orientation == ScreenOrientation.PortraitUpsideDown ? StyleKeyword.Auto : bottom + Margin;
			screenActions.style.width = alongSide ? ControlSize : StyleKeyword.Auto;
			screenActions.style.height = alongSide ? StyleKeyword.Auto : ControlSize;

			for (int i = 0; i < screenActions.childCount; i++)
			{
				VisualElement item = screenActions[i];
				item.style.marginLeft = item.style.marginRight = alongSide ? 0 : ActionGap / 2;
				item.style.marginTop = item.style.marginBottom = alongSide ? ActionGap / 2 : 0;
			}

			// Reserve the same edge while the menu is closed so a toggle never moves under a finger.
			float actionSpace = BesideHeadset ? Margin : ControlSize + Margin;
			float panelLeft = left + (orientation == ScreenOrientation.LandscapeRight ? actionSpace : Margin);
			float panelRight = right + (orientation == ScreenOrientation.LandscapeLeft ? actionSpace : Margin);
			float panelTop = top + (orientation == ScreenOrientation.PortraitUpsideDown ? actionSpace : Margin);
			float panelBottom = bottom + (orientation == ScreenOrientation.Portrait ? actionSpace : Margin);
			Place(menuDocument, panelLeft, panelTop, panelRight, panelBottom);
			VisualElement root = menuDocument.rootVisualElement;
			float width = panelSize.x - panelLeft - panelRight;
			float height = panelSize.y - panelTop - panelBottom;
			ApplyMenuLayout(root, width, height, true);
			root.EnableInClassList("palette-docked", appliedGamePanelIsThePalette);
			if (appliedGamePanelIsThePalette)
				DockGamePanelAsPalette(left + Margin, right + Margin, bottom + Margin);
			// over the palette's top right corner
			deleteAimedObjectButton.style.right = right + Margin;
			deleteAimedObjectButton.style.bottom = bottom + Margin + PaletteHeight + Margin;

			cameraScreen?.Layout(left, top, right, bottom, orientation);
			weaponPicker?.Layout(panelLeft, panelRight, panelBottom);
			PlaceAlongScreenBottom(editorDocument, left + Margin, right + Margin, bottom + Margin);
		}

		internal static void ApplyMenuLayout(VisualElement root, float width, float height, bool touch)
		{
			bool narrow = touch && width < 570;
			bool stacked = narrow && height >= 432;
			root.EnableInClassList(TouchScreenUssClassName, touch);
			root.EnableInClassList("narrow-screen", narrow);
			root.EnableInClassList("stacked-screen", stacked);
			root.EnableInClassList("compact-screen", touch && height < (stacked ? 540 : 380));
		}

		private void DockGamePanelAsPalette(float left, float right, float bottom)
		{
			VisualElement root = menu.GamePanel.GetComponent<UIDocument>().rootVisualElement;
			if (root == null) return;
			root.style.left = left;
			root.style.right = right;
			root.style.bottom = bottom;
			root.style.top = StyleKeyword.Auto;
			root.style.height = PaletteHeight;
		}

		// as tall as its content, on the screen's bottom edge however the phone is turned: the editor's rows scroll sideways
		private static void PlaceAlongScreenBottom(UIDocument document, float left, float right, float bottom)
		{
			VisualElement root = document != null ? document.rootVisualElement : null;
			if (root == null) return;
			root.AddToClassList(TouchScreenUssClassName);
			root.style.width = StyleKeyword.Auto;
			root.style.height = StyleKeyword.Auto;
			root.style.position = Position.Absolute;
			root.style.left = left;
			root.style.right = right;
			root.style.top = StyleKeyword.Auto;
			root.style.bottom = bottom;
		}

		// a document laid out at its headset size (the HUD's 800 × 600), scaled down to fit the space
		// between the insets and centered in it, so its text keeps its proportions and wrapping
		private static void FitDesignSize(UIDocument document, Vector2 panelSize, float left, float top, float right, float bottom)
		{
			VisualElement root = document != null ? document.rootVisualElement : null;
			if (root == null) return;
			Vector2 design = document.worldSpaceSize;
			float width = panelSize.x - left - right, height = panelSize.y - top - bottom;
			float scale = Mathf.Min(1, width / design.x, height / design.y);
			root.style.position = Position.Absolute;
			root.style.right = root.style.bottom = StyleKeyword.Auto;
			root.style.left = left + (width - design.x * scale) / 2;
			root.style.top = top + (height - design.y * scale) / 2;
			root.style.width = design.x;
			root.style.height = design.y;
			root.style.transformOrigin = new TransformOrigin(0, 0);
			root.style.scale = new Scale(new Vector2(scale, scale));
		}

		private static void Place(UIDocument document, float left, float top, float right, float bottom)
		{
			VisualElement root = document != null ? document.rootVisualElement : null;
			if (root == null) return;
			// the touch-screen class lets fixed-size headset menus take the room there is
			root.AddToClassList(TouchScreenUssClassName);
			// a world-space document's root carries its fixed size, which would override the insets
			root.style.width = StyleKeyword.Auto;
			root.style.height = StyleKeyword.Auto;
			root.style.position = Position.Absolute;
			root.style.left = left;
			root.style.top = top;
			root.style.right = right;
			root.style.bottom = bottom;
		}

		// the rig's interfaces that follow a controller or a hand have nothing to follow on a phone: the score moves
		// to the top of the screen and the map editor's palette to the bottom
		private void PutAwayControllerInterfaces()
		{
			foreach (ScoreHUDHandSelector selector in GetComponentsInChildren<ScoreHUDHandSelector>(true))
			{
				selector.enabled = false;
				if (selector.TryGetComponent(out HandHUDPositioner positioner)) positioner.enabled = false;
				if (!selector.TryGetComponent(out UIDocument score)) continue;
				score.panelSettings = screenPanel;
				VisualElement root = score.rootVisualElement;
				if (root == null) continue;
				root.style.position = Position.Absolute;
				root.style.left = root.style.right = 0;
				root.style.top = Margin;
				root.style.alignItems = Align.Center;
				root.pickingMode = PickingMode.Ignore;
				scoreRoots.Add(root);
				VisualElement hud = root.Q("hand-hud-root");
				if (hud != null) hud.style.display = DisplayStyle.Flex;
			}

			PaletteMenu palette = GetComponentInChildren<PaletteMenu>(true);
			if (palette != null && palette.TryGetComponent(out editorDocument))
			{
				editorDocument.panelSettings = screenPanel;
				palette.TryGetComponent(out editorPanel);
			}
		}

		private static void Display(VisualElement element, bool shown) =>
			element.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;

		private void ColorReticle(byte team) => reticle.style.backgroundColor = Teams.Colors[team];

		private static VisualElement CenteredDot(string name, float size)
		{
			VisualElement dot = new() { name = name, pickingMode = PickingMode.Ignore };
			dot.style.position = Position.Absolute;
			dot.style.width = dot.style.height = size;
			dot.style.left = dot.style.top = Length.Percent(50);
			dot.style.translate = new Translate(-size / 2, -size / 2);
			SetRadius(dot, size / 2);
			return dot;
		}

		private static void SetRadius(VisualElement element, float radius) =>
			element.style.borderTopLeftRadius = element.style.borderTopRightRadius =
				element.style.borderBottomLeftRadius = element.style.borderBottomRightRadius = radius;

		private static void SetBorder(VisualElement element, float width, Color color)
		{
			element.style.borderLeftWidth = element.style.borderRightWidth = element.style.borderTopWidth = element.style.borderBottomWidth = width;
			element.style.borderLeftColor = element.style.borderRightColor = element.style.borderTopColor = element.style.borderBottomColor = color;
		}
	}
}
