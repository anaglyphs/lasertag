using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>
	/// Plays the sounds stylesheets name for presses and page changes in every <see cref="UIDocument"/> below this
	/// object. Properties are read from the element or its nearest ancestor that sets them; "none" is silent:
	/// <c>--click-sound</c> on controls, or the property a control's press names, <c>--nav-push-sound</c>, <c>--nav-back-sound</c>,
	/// <c>--nav-present-sound</c> (or the property a modal page names) and <c>--nav-dismiss-sound</c> on nav views.
	/// One press plays one sound: a page change beats the click that caused it.
	/// </summary>
	[RequireComponent(typeof(AudioSource))]
	public class UISounds : MonoBehaviour
	{
		private static readonly CustomStyleProperty<string> clickSoundProperty = new(ControlActivatedEvent.ClickSoundProperty);
		private static readonly Dictionary<string, CustomStyleProperty<string>> soundPropertiesByName = new();
		private static readonly CustomStyleProperty<string> pushSoundProperty = new("--nav-push-sound");
		private static readonly CustomStyleProperty<string> backSoundProperty = new("--nav-back-sound");
		private static readonly CustomStyleProperty<string> presentSoundProperty = new("--nav-present-sound");
		private static readonly CustomStyleProperty<string> dismissSoundProperty = new("--nav-dismiss-sound");

		[SerializeField] private UISoundSet sounds;

		private AudioSource audioSource;
		private UIDocument[] documents;
		private readonly Dictionary<UIDocument, VisualElement> hookedRoots = new();
		private string pendingSoundName;
		private bool pendingIsNavigation;

		private void Awake()
		{
			audioSource = GetComponent<AudioSource>();
			documents = GetComponentsInChildren<UIDocument>(true);
		}

		private void OnDisable()
		{
			foreach (VisualElement root in hookedRoots.Values) Unhook(root);
			hookedRoots.Clear();
			pendingSoundName = null;
		}

		// a document rebuilds its root when re-enabled
		private void LateUpdate()
		{
			foreach (UIDocument document in documents)
			{
				VisualElement root = document != null ? document.rootVisualElement : null;
				hookedRoots.TryGetValue(document, out VisualElement hooked);
				if (root == hooked) continue;
				if (hooked != null) Unhook(hooked);
				if (root != null)
				{
					root.RegisterCallback<ControlActivatedEvent>(OnControlActivated);
					root.RegisterCallback<NavigatedEvent>(OnNavigated);
				}
				hookedRoots[document] = root;
			}

			if (pendingSoundName != null && audioSource.isActiveAndEnabled && sounds.Find(pendingSoundName) is AudioClip clip)
				audioSource.PlayOneShot(clip);
			pendingSoundName = null;
			pendingIsNavigation = false;
		}

		private void Unhook(VisualElement root)
		{
			root.UnregisterCallback<ControlActivatedEvent>(OnControlActivated);
			root.UnregisterCallback<NavigatedEvent>(OnNavigated);
		}

		private void OnControlActivated(ControlActivatedEvent evt)
		{
			if (pendingIsNavigation) return;
			var control = evt.target as VisualElement;
			string soundName = FindSoundName(control, SoundPropertyNamed(evt.SoundProperty));
			// a control's own sound without clips falls back to the click
			if (soundName == null || soundName != "none" && !sounds.HasClips(soundName))
				soundName = FindSoundName(control, clickSoundProperty);
			pendingSoundName = soundName;
		}

		private static CustomStyleProperty<string> SoundPropertyNamed(string propertyName)
		{
			if (!soundPropertiesByName.TryGetValue(propertyName, out CustomStyleProperty<string> property))
				soundPropertiesByName[propertyName] = property = new CustomStyleProperty<string>(propertyName);
			return property;
		}

		private void OnNavigated(NavigatedEvent evt)
		{
			CustomStyleProperty<string> property = evt.Kind switch
			{
				NavigationKind.Push => pushSoundProperty,
				NavigationKind.Back => backSoundProperty,
				NavigationKind.PresentModal => presentSoundProperty,
				_ => dismissSoundProperty
			};
			var view = evt.target as VisualElement;
			string soundName = evt.SoundProperty != null ? FindSoundName(view, SoundPropertyNamed(evt.SoundProperty)) : null;
			// a page's own sound without clips falls back to the kind's
			if (soundName == null || !sounds.HasClips(soundName))
				soundName = FindSoundName(view, property);
			if (soundName == null || !sounds.HasClips(soundName)) return;
			pendingSoundName = soundName;
			pendingIsNavigation = true;
		}

		private string FindSoundName(VisualElement element, CustomStyleProperty<string> property)
		{
			if (sounds == null || element == null || !IsDisplayed(element)) return null;
			for (VisualElement e = element; e != null; e = e.hierarchy.parent)
				if (e.customStyle.TryGetValue(property, out string soundName))
					return soundName;
			return null;
		}

		private static bool IsDisplayed(VisualElement element)
		{
			for (VisualElement e = element; e != null; e = e.hierarchy.parent)
				if (e.resolvedStyle.display == DisplayStyle.None) return false;
			return true;
		}
	}
}
