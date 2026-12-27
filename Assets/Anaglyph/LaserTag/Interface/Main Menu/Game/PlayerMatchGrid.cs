using Anaglyph.Menu;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Applies the player menu's slider behavior to the shared match choices.</summary>
	internal static class PlayerMatchGrid
	{
		public static MatchSettingsBinder Bind(VisualElement root)
		{
			MatchSettingsBinder settings = new(root, infiniteRoundsLabel: "<size=125%><b>∞</b></size>");
			root.Query<DetentField>().ForEach(field => field.PreviewOnHover = true);
			Require<DetentField>(root, "round-time-field").UseMarkBounds = true;
			DetentField target = Require<DetentField>(root, "score-target-field");
			for (int i = 4; i < target.childCount; i += 5)
				target.AddMarkClass(i, "score-tick--major");
			return settings;
		}
	}
}
