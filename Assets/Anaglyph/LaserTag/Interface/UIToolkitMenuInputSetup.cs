using Anaglyph.Menu;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace Anaglyph.LaserTag.Interface
{
	[DefaultExecutionOrder(-1000)]
	[DisallowMultipleComponent]
	[RequireComponent(typeof(PanelInputConfiguration))]
	[RequireComponent(typeof(XRUIToolkitManager))]
	public sealed class UIToolkitMenuInputSetup : MonoBehaviour
	{
		private const string BackActionName = "OnBack";

		private void Awake()
		{
			PanelInputConfiguration configuration =
				GetComponent<PanelInputConfiguration>();
			configuration.processWorldSpaceInput = true;
			configuration.panelInputRedirection =
				PanelInputConfiguration.PanelInputRedirection.Never;
			configuration.autoCreatePanelComponents = true;

			XRUIInputModule inputModule = FindFirstObjectByType<XRUIInputModule>();
			if (inputModule != null)
				inputModule.bypassUIToolkitEvents = false;
		}

		private void OnEnable()
		{
			HandInput.Registered += ListenForBack;
			foreach (HandInput hand in HandInput.Hands.Values)
				ListenForBack(hand);
		}

		private void OnDisable()
		{
			HandInput.Registered -= ListenForBack;
			foreach (HandInput hand in HandInput.Hands.Values)
				if (hand != null && hand.Actions.FindAction(BackActionName) is InputAction back)
					back.performed -= GoBackInRayHoveredMenu;
		}

		// Registered fires on every enable of a hand, so drop any earlier subscription first
		private void ListenForBack(HandInput hand)
		{
			if (hand == null || hand.Actions.FindAction(BackActionName) is not InputAction back) return;
			back.performed -= GoBackInRayHoveredMenu;
			back.performed += GoBackInRayHoveredMenu;
		}

		// Only Back inside the main panel can leave a match.
		private static void GoBackInRayHoveredMenu(InputAction.CallbackContext context)
		{
			foreach (HandInput hand in HandInput.Hands.Values)
			{
				if (hand == null || hand.Actions.FindAction(BackActionName) != context.action) continue;
				UIDocument document = hand.RayHoveredDocument;
				if (document == null) return;
				NavView.PointerBackResult result = NavView.TryGoBackUnderPointerIn(document.rootVisualElement);
				if (result == NavView.PointerBackResult.WentBack) return;

				MainMenuController mainMenu = document.GetComponentInParent<MainMenuController>();
				if (mainMenu == null || !mainMenu.IsVisible || mainMenu.Gate.Access != GateMenu.AccessState.Granted) return;
				// Back over the tabs is outside the session navigation and only closes the menu.
				if (result == NavView.PointerBackResult.AllAtFirstPage) mainMenu.SetVisible(false);
				else if (document.gameObject == mainMenu.GamePanel.gameObject) mainMenu.BackFromRoot(blocked: true);
				return;
			}
		}
	}
}
