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

			ActiveChanged.Invoke(active);
		}
	}
}
