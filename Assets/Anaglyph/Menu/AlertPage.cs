using System;
using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>Text for an <see cref="AlertPage"/>: a plain string, or a binding such as a LocalizedString that keeps it current.</summary>
	public readonly struct AlertText
	{
		private readonly string text;
		private readonly Binding binding;

		private AlertText(string text, Binding binding)
		{
			this.text = text;
			this.binding = binding;
		}

		public bool IsEmpty => text == null && binding == null;

		public static implicit operator AlertText(string text) => new(text, null);
		public static implicit operator AlertText(Binding binding) => new(null, binding);

		internal void ApplyTo(VisualElement element, string property, Action<string> setText)
		{
			element.ClearBinding(property);
			if (binding != null) element.SetBinding(property, binding);
			else setText(text ?? "");
		}
	}

	/// <summary>
	/// A modal <see cref="NavPage"/> with a title above its body, and one or two buttons.
	/// <see cref="AlertPresenter"/> fills and shows it.
	/// </summary>
	[UxmlElement]
	public partial class AlertPage : NavPage
	{
		public new static readonly string ussClassName = "alert";
		public static readonly string errorUssClassName = "alert--error";
		public static readonly string contentUssClassName = "alert__content";
		public static readonly string titleUssClassName = "alert__title";
		public static readonly string bodyUssClassName = "alert__body";
		public static readonly string primaryButtonUssClassName = "alert__primary-button";
		public static readonly string secondaryButtonUssClassName = "alert__secondary-button";
		/// <summary>The USS property naming the sound an error alert presents with, in place of <c>--nav-present-sound</c>.</summary>
		public const string ErrorSoundProperty = "--alert-error-sound";

		public Label Title { get; } = new() { name = "alert-title" };
		public Label Body { get; } = new() { name = "alert-body" };
		public Button PrimaryButton { get; }
		public Button SecondaryButton { get; }

		public event Action PrimaryPressed = delegate { };
		public event Action SecondaryPressed = delegate { };

		public AlertPage() : this(new Button(), new Button()) { }

		protected AlertPage(Button primaryButton, Button secondaryButton)
		{
			PrimaryButton = primaryButton;
			SecondaryButton = secondaryButton;
			PrimaryButton.name = "alert-primary-button";
			SecondaryButton.name = "alert-secondary-button";
			AddToClassList(ussClassName);
			ShowBackButton = false;

			VisualElement content = new();
			content.AddToClassList(contentUssClassName);
			Title.AddToClassList(titleUssClassName);
			Body.AddToClassList(bodyUssClassName);
			PrimaryButton.AddToClassList(primaryButtonUssClassName);
			SecondaryButton.AddToClassList(secondaryButtonUssClassName);
			// PressClickable set here survives MakeButtonsActOnPress, which leaves press clickables alone
			PrimaryButton.clickable = new PressClickable(() => PrimaryPressed.Invoke());
			SecondaryButton.clickable = new PressClickable(() => SecondaryPressed.Invoke());

			content.Add(Title);
			content.Add(Body);
			content.Add(PrimaryButton);
			content.Add(SecondaryButton);
			Add(content);
		}

		/// <summary>Marks the alert as an error: the <c>alert--error</c> class and the error present sound.</summary>
		public bool IsError
		{
			get => ClassListContains(errorUssClassName);
			set
			{
				EnableInClassList(errorUssClassName, value);
				ModalPresentSoundProperty = value ? ErrorSoundProperty : null;
			}
		}

		public void SetTitle(AlertText title) => title.ApplyTo(Title, "text", text => Title.text = text);
		public void SetBody(AlertText body) => body.ApplyTo(Body, "text", text => Body.text = text);
		public void SetPrimary(AlertText text, bool destructive)
		{
			text.ApplyTo(PrimaryButton, "text", value => PrimaryButton.text = value);
			PrimaryButton.EnableInClassList("destructive", destructive);
		}

		/// <summary>Empty text hides the secondary button.</summary>
		public void SetSecondary(AlertText text)
		{
			text.ApplyTo(SecondaryButton, "text", value => SecondaryButton.text = value);
			SecondaryButton.style.display = text.IsEmpty ? DisplayStyle.None : DisplayStyle.Flex;
		}
	}
}
