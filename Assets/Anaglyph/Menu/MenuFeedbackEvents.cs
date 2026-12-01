using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>A button or toggle acted on a player's press. Bubbles from the control.</summary>
	public class ControlActivatedEvent : EventBase<ControlActivatedEvent>
	{
		public const string ClickSoundProperty = "--click-sound";

		/// <summary>The USS property naming this press's sound; <see cref="ClickSoundProperty"/> unless the control says otherwise.</summary>
		public string SoundProperty { get; private set; }

		protected override void Init()
		{
			base.Init();
			bubbles = true;
			SoundProperty = ClickSoundProperty;
		}

		public static void Send(VisualElement control, string soundProperty = ClickSoundProperty)
		{
			using ControlActivatedEvent evt = GetPooled();
			evt.SoundProperty = soundProperty;
			evt.target = control;
			control.SendEvent(evt);
		}
	}

	public enum NavigationKind { Push, Back, PresentModal, DismissModal }

	/// <summary>A <see cref="NavView"/> changed page. Bubbles from the view.</summary>
	public class NavigatedEvent : EventBase<NavigatedEvent>
	{
		public NavigationKind Kind { get; private set; }

		/// <summary>The USS property naming this change's sound; null for the kind's own.</summary>
		public string SoundProperty { get; private set; }

		protected override void Init()
		{
			base.Init();
			bubbles = true;
			SoundProperty = null;
		}

		public static void Send(NavView view, NavigationKind kind, string soundProperty = null)
		{
			using NavigatedEvent evt = GetPooled();
			evt.Kind = kind;
			evt.SoundProperty = soundProperty;
			evt.target = view;
			view.SendEvent(evt);
		}
	}
}
