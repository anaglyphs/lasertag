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

		/// <summary>Someone asked the editor to show space alignment and its tag tools.</summary>
		public static event Action TagRegistrationRequested = delegate { };

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Init()
		{
			ActiveChanged = delegate { };
			TagRegistrationRequested = delegate { };
			HandPaletteHiddenChanged = delegate { };
			HandPaletteHidden = false;
			SetActive(false);
		}

		/// <summary>
		/// Opens space alignment with tag tools. The session asks for this when its host has no
		/// registered tags and no way to register any itself.
		/// </summary>
		public static void RequestTagRegistration()
		{
			SetActive(true);
			MapEditorTool.SetMode(MapEditorTool.Mode.Tags);
			TagRegistrationRequested.Invoke();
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
