using Anaglyph.LaserTag.Matches;
using Anaglyph.XR.Input;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.LaserTag.Interface.HUD
{
	public class ScoreHUDHandSelector : MonoBehaviour
	{
		[SerializeField] private HandHUDPositioner positioner;
		
		private VisualElement hud;
		private HandInput leftHand, rightHand;

		private void OnEnable()
		{
			hud = GetComponent<UIDocument>().rootVisualElement;
			HUDElement.SetDisplayed(hud, false);

			if (didStart) Setup();
		}

		private void Start()
		{
			Setup();
		}

		private void Setup()
		{
			leftHand = HandInput.Hands[Handedness.Left];
			rightHand = HandInput.Hands[Handedness.Right];

			leftHand.IsTrackingChanged += OnHandTrackingStateChanged;
			rightHand.IsTrackingChanged += OnHandTrackingStateChanged;
			Dominance.Changed += SetHand;
			MatchReferee.StateChanged += HandleMatchStateChanged;

			SetHand();
		}

		private void OnDisable()
		{
			if (hud != null) HUDElement.SetDisplayed(hud, false);
			if(positioner != null) positioner.SetHand(null);
			
			if(leftHand != null) leftHand.IsTrackingChanged -= OnHandTrackingStateChanged;
			if(rightHand != null) rightHand.IsTrackingChanged -= OnHandTrackingStateChanged;
			Dominance.Changed -= SetHand;
			MatchReferee.StateChanged -= HandleMatchStateChanged;
		}

		private void HandleMatchStateChanged(MatchState _) => SetHand();

		private void OnHandTrackingStateChanged(bool _) => SetHand();

		private void SetHand()
		{
			HandInput dominant = Dominance.Hand == Handedness.Left ? leftHand : rightHand;
			HandInput other = dominant == leftHand ? rightHand : leftHand;
			HandInput follow = dominant.IsTracking ? dominant : other.IsTracking ? other : null;

			bool visible = follow != null && MatchReferee.State != MatchState.NotPlaying;
			positioner.SetHand(visible ? follow : null);
			HUDElement.SetDisplayed(hud, visible);
		}
	}
}
