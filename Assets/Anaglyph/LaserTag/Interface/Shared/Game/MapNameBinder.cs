using System;
using Anaglyph.LaserTag.Maps;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>Binds the current map's name independently of page layout or editing tools.</summary>
	public sealed class MapNameBinder : IDisposable
	{
		private readonly TextField field;
		private readonly Label note;
		private string boundMapId;

		public MapNameBinder(VisualElement root)
		{
			field = Require<TextField>(root, "map-name-field");
			note = Require<Label>(root, "map-name-note");
			field.RegisterCallback<FocusOutEvent>(OnCommitted);
			MenuCopy.Changed += Refresh;
			SpaceManager.SpaceChanged += Refresh;
			SpaceManager.MapChanged += Refresh;
		}

		public void Dispose()
		{
			field.UnregisterCallback<FocusOutEvent>(OnCommitted);
			MenuCopy.Changed -= Refresh;
			SpaceManager.SpaceChanged -= Refresh;
			SpaceManager.MapChanged -= Refresh;
		}

		private void OnCommitted(FocusOutEvent _)
		{
			SpaceManager manager = SpaceManager.Instance;
			Map map = manager?.Map;
			if (map != null && map.id == boundMapId && map.name != field.value)
				manager.RenameMap(field.value);
			ShowName(manager?.Map);
		}

		public void Refresh()
		{
			SpaceManager manager = SpaceManager.Instance;
			string blocker = manager != null ? manager.RenameMapBlocker() : MenuCopy.Get("Map", "maps.unavailable");
			field.SetEnabled(blocker == null);
			note.text = blocker ?? "";
			note.style.display = blocker == null ? DisplayStyle.None : DisplayStyle.Flex;
			// A refresh must not replace a name the user is still typing.
			if (field.panel?.focusController?.focusedElement is VisualElement focused &&
			    (focused == field || field.Contains(focused))) return;
			ShowName(manager?.Map);
		}

		private void ShowName(Map map)
		{
			boundMapId = map?.id;
			string name = map?.name ?? "";
			if (field.value != name) field.SetValueWithoutNotify(name);
		}
	}
}
