using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace Anaglyph.XR.Input
{
	/// <summary>Whether a finger is down on a screen-space UI Toolkit element: on phones a tap both fires and presses buttons.</summary>
	public static class ScreenSpaceUIHit
	{
		public static bool IsPrimaryTouchOverUI() => PickedUnderPrimaryTouch() != null;

		/// <summary>The screen-space element under the primary touch; null over the view, and once the finger has lifted.</summary>
		public static VisualElement PickedUnderPrimaryTouch()
		{
			Touchscreen touchscreen = Touchscreen.current;
			if (touchscreen == null || !touchscreen.primaryTouch.press.isPressed) return null;
			Vector2 screen = touchscreen.primaryTouch.position.ReadValue();
			return Picked(new Vector2(screen.x, Screen.height - screen.y));
		}

		/// <summary><paramref name="screenTopLeft"/> in pixels from the screen's top-left corner, as panels count them.</summary>
		public static bool IsOverUI(Vector2 screenTopLeft) => Picked(screenTopLeft) != null;

		private static UIDocument screen;
		private static int pickedFrame = -1;
		private static Vector2 pickedAt;
		private static VisualElement pickedElement;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			screen = null;
			pickedFrame = -1;
			pickedAt = default;
			pickedElement = null;
		}

		public static void SetScreen(UIDocument document)
		{
			screen = document;
			pickedFrame = -1;
			pickedElement = null;
		}

		public static void ClearScreen(UIDocument document)
		{
			if (screen == document) SetScreen(null);
		}

		private static VisualElement Picked(Vector2 screenTopLeft)
		{
			if (pickedFrame == Time.frameCount && pickedAt == screenTopLeft) return pickedElement;
			pickedFrame = Time.frameCount;
			pickedAt = screenTopLeft;
			return pickedElement = PickOnScreen(screenTopLeft);
		}

		private static VisualElement PickOnScreen(Vector2 screenTopLeft)
		{
			if (screen == null || !screen.isActiveAndEnabled) return null;
			VisualElement root = screen.rootVisualElement;
			IPanel panel = root?.panel;
			if (panel == null) return null;

			VisualElement picked = panel.Pick(RuntimePanelUtils.ScreenToPanel(panel, screenTopLeft));
			// The overlay and its sibling documents share one panel. Their roots are clear screen.
			if (picked == null || picked == root.parent || picked.parent == root.parent) return null;
			return picked;
		}
	}
}
