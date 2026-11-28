using Anaglyph.XR.Input;
using UnityEngine;

namespace Anaglyph.LaserTag.MapEditor
{
	public class Palette : MonoBehaviour
	{
		private HandSubject handSubject;

		private void Awake()
		{
			TryGetComponent(out handSubject);
		}

		private void Start()
		{
			MapEditor.ActiveChanged += OnEditorActiveChanged;
			MapEditor.HandPaletteHiddenChanged += ShowWhileWanted;
			ShowWhileWanted();

			Dominance.Changed += FollowOffHand;
			FollowOffHand();
		}

		private void OnDestroy()
		{
			MapEditor.ActiveChanged -= OnEditorActiveChanged;
			MapEditor.HandPaletteHiddenChanged -= ShowWhileWanted;
			Dominance.Changed -= FollowOffHand;
		}

		private void OnEditorActiveChanged(bool _) => ShowWhileWanted();

		private void ShowWhileWanted() => gameObject.SetActive(MapEditor.IsActive && !MapEditor.HandPaletteHidden);

		private void FollowOffHand()
		{
			handSubject.Assign(HandInput.Get(Dominance.Hand == Handedness.Left ? Handedness.Right : Handedness.Left));
		}
	}
}
