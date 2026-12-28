using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Localization;
using UnityEngine.UIElements;

namespace Anaglyph
{
	/// <summary>Updates static UXML strings on localization changes without per-frame binding checks.</summary>
	public sealed class StaticMenuLocalization : IDisposable
	{
		private static readonly Dictionary<(VisualElement, BindingId), Action> subscriptions = new();
		private readonly List<Action> restoreBindings = new();

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void Reset()
		{
			if (subscriptions.Count == 0) return;
			foreach (Action release in new List<Action>(subscriptions.Values)) release();
		}

		internal static void Release(VisualElement element, BindingId property)
		{
			if (subscriptions.TryGetValue((element, property), out Action release)) release();
		}

		public void Bind(VisualElement root)
		{
			List<BindingInfo> bindings = new();
			root.Query().ForEach(element => element.GetBindingInfos(bindings));
			foreach (BindingInfo binding in bindings)
			{
				// Controller strings carry an argument list even when there are no substitutions.
				if (binding.binding is not LocalizedString source || source.IsEmpty ||
				    source.Count != 0 || source.Arguments != null) continue;

				Subscribe(binding.targetElement, binding.bindingId, source);
			}
		}

		private void Subscribe(VisualElement element, BindingId property, LocalizedString source)
		{
			bool released = false;
			subscriptions.Add((element, property), ReleaseSubscription);

			// Keep the localization load alive while UI Toolkit releases its own listener.
			source.StringChanged += Apply;
			if (released) return;
			element.ClearBinding(property);
			restoreBindings.Add(Restore);

			void Apply(string value)
			{
				if (released) return;
				Binding current = element.GetBinding(property);
				if (current != null && current != source)
				{
					ReleaseSubscription();
					return;
				}

				VisualElement target = element;
				if (!ConverterGroups.TrySetValueGlobal(ref target, property, value, out _))
					Restore();
			}

			void Restore()
			{
				if (released) return;
				if (!element.HasBinding(property)) element.SetBinding(property, source);
				ReleaseSubscription();
			}

			void ReleaseSubscription()
			{
				if (released) return;
				released = true;
				subscriptions.Remove((element, property));
				source.StringChanged -= Apply;
			}
		}

		public void Dispose()
		{
			foreach (Action restore in restoreBindings) restore();
			restoreBindings.Clear();
		}
	}
}
