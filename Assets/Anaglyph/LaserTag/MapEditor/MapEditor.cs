using System;
using Anaglyph.LaserTag.MapEditor.Tools;
using Anaglyph.LaserTag.Weapons;
using UnityEngine;

namespace Anaglyph.LaserTag.MapEditor
{
	public static class MapEditor
	{
		public static bool IsActive { get; private set; }
		public static event Action<bool> ActiveChanged = delegate { };

		private static float? scanFade;
		public static float ScanOpacity => scanFade ?? (IsActive ? 1 : 0);
		public static event Action<float> ScanOpacityChanged = delegate { };

		// The palette can reveal the scan before placement tools are armed.
		public static void SetScanFade(float? opacity)
		{
			float previous = ScanOpacity;
			scanFade = opacity;
			if (previous != ScanOpacity) ScanOpacityChanged.Invoke(ScanOpacity);
		}

		/// <summary>Another interface offers the editor's tools: the hand palette stays away.</summary>
		public static bool HandPaletteHidden { get; private set; }
		public static event Action HandPaletteHiddenChanged = delegate { };

		public static void SetHandPaletteHidden(bool hidden)
		{
			if (HandPaletteHidden == hidden) return;
			HandPaletteHidden = hidden;
			HandPaletteHiddenChanged.Invoke();
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Init()
		{
			ActiveChanged = delegate { };
			ScanOpacityChanged = delegate { };
			scanFade = null;
			HandPaletteHiddenChanged = delegate { };
			HandPaletteHidden = false;
			SetActive(false);
		}

		public static void SetActive(bool active)
		{
			if (active == IsActive) return;
			IsActive = active;
			if (!active)
			{
				MapEditorTool.SetMode(MapEditorTool.Mode.Move);
				Maps.SpaceManager.Instance?.Save();
			}

			WeaponSwitcher.Instance?.SetWeaponsPutAway(nameof(MapEditor), IsActive);

			if (!scanFade.HasValue) ScanOpacityChanged.Invoke(ScanOpacity);
			ActiveChanged.Invoke(active);
		}
	}
}
