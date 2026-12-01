using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace Anaglyph.Menu
{
	/// <summary>One message for an <see cref="AlertPage"/>. Pressing either button closes it, then runs that button's action.</summary>
	public sealed class Alert
	{
		public AlertText Title;
		public AlertText Body;
		public AlertText PrimaryText;
		public Action Primary;
		public bool PrimaryIsDestructive;
		/// <summary>Empty hides the secondary button.</summary>
		public AlertText SecondaryText;
		public Action Secondary;
		public bool IsError;
		/// <summary>Whether a back press closes it, running neither action.</summary>
		public bool UserDismissible;
		/// <summary>Alerts sharing an id are queued once.</summary>
		public string Id;
	}

	/// <summary>
	/// Shows queued <see cref="Alert"/>s one at a time, in order, on an <see cref="AlertPage"/>.
	/// The queue outlives <see cref="Unbind"/>, so alerts raised while the menu is closed wait for it.
	/// </summary>
	public class AlertPresenter
	{
		public const int DefaultPriority = 200;

		private readonly List<Alert> queue = new();
		private NavView navigation;
		private AlertPage page;
		private Alert rendered;
		private bool userWentBack;

		public int Priority { get; set; } = DefaultPriority;
		public Alert Current => queue.Count > 0 ? queue[0] : null;
		public bool IsQueued(Alert alert) => queue.Contains(alert);

		/// <summary>Binds to the <see cref="AlertPage"/> that is a direct child of <paramref name="navigation"/>.</summary>
		public void Bind(NavView navigation)
		{
			AlertPage alertPage = null;
			foreach (VisualElement child in navigation.Children())
				if (child is AlertPage found) { alertPage = found; break; }
			if (alertPage == null)
				throw new InvalidOperationException($"'{navigation.name}' has no AlertPage.");
			Bind(alertPage);
		}

		public void Bind(AlertPage alertPage)
		{
			Unbind();
			navigation = alertPage.hierarchy.parent as NavView
				?? throw new InvalidOperationException($"Alert page '{alertPage.name}' must be a direct child of a NavView.");
			page = alertPage;
			page.PrimaryPressed += OnPrimaryPressed;
			page.SecondaryPressed += OnSecondaryPressed;
			page.NavigatingBack += OnPageNavigatingBack;
			navigation.Changed += OnNavigationChanged;
			Present();
		}

		public void Unbind()
		{
			if (page == null) return;
			page.PrimaryPressed -= OnPrimaryPressed;
			page.SecondaryPressed -= OnSecondaryPressed;
			page.NavigatingBack -= OnPageNavigatingBack;
			navigation.Changed -= OnNavigationChanged;
			page = null;
			navigation = null;
			rendered = null;
			userWentBack = false;
		}

		public void Show(Alert alert)
		{
			if (alert == null || queue.Contains(alert)) return;
			if (alert.Id != null && queue.Exists(queued => queued.Id == alert.Id)) return;
			queue.Add(alert);
			Present();
		}

		public void Hide(Alert alert)
		{
			if (alert != null && queue.Remove(alert)) Present();
		}

		public void SetShown(Alert alert, bool shown)
		{
			if (shown) Show(alert);
			else Hide(alert);
		}

		private void Present()
		{
			if (page == null) return;
			Alert next = Current;
			if (next != null && next != rendered) Render(next);
			rendered = next;
			navigation.SetModalPresented(page, next != null, Priority);
		}

		private void Render(Alert alert)
		{
			page.SetTitle(alert.Title);
			page.SetBody(alert.Body);
			page.SetPrimary(alert.PrimaryText, alert.PrimaryIsDestructive);
			page.SetSecondary(alert.SecondaryText);
			page.IsError = alert.IsError;
			page.ModalUserDismissible = alert.UserDismissible;
		}

		private void OnPrimaryPressed() => CloseCurrent()?.Primary?.Invoke();
		private void OnSecondaryPressed() => CloseCurrent()?.Secondary?.Invoke();

		private Alert CloseCurrent()
		{
			Alert closed = Current;
			if (closed == null) return null;
			queue.RemoveAt(0);
			Present();
			return closed;
		}

		// A back press dismisses the page inside the navigation's own change; the next alert is presented once it settles
		private void OnPageNavigatingBack()
		{
			if (Current != null) userWentBack = true;
		}

		private void OnNavigationChanged(NavPage _)
		{
			if (!userWentBack) return;
			userWentBack = false;
			CloseCurrent();
		}
	}
}
