using System;
using Anaglyph.Menu;
using Anaglyph.Netcode;

namespace Anaglyph.LaserTag.Interface
{
	public enum MenuErrorArea { Connection, Game }

	/// <summary>A menu's alerts, including the netcode and alignment errors that belong to its <see cref="MenuErrorArea"/>.</summary>
	public sealed class MenuAlerts : AlertPresenter, IDisposable
	{
		private readonly MenuErrorArea area;

		public MenuAlerts(MenuErrorArea area)
		{
			this.area = area;
			Maps.SpaceManager.AlignmentErrorRaised += OnAlignmentError;
			NetcodeManagement.ErrorRaised += OnNetcodeError;
		}

		/// <summary>An error with a dismiss button. Errors sharing an id queue once.</summary>
		public static Alert Error(AlertText title, AlertText body, string id = null) => new()
		{
			Title = title,
			Body = body,
			PrimaryText = MenuCopy.String("ConnectionMenu", "ConnectionErrorPage.dismiss-error-button.text"),
			IsError = true,
			Id = id
		};

		public static Alert LocalizedError(string table, string titleKey, string bodyKey, params object[] arguments) =>
			Error(MenuCopy.String(table, titleKey, arguments), MenuCopy.String(table, bodyKey, arguments),
				$"{table}/{titleKey}/{bodyKey}");

		private void OnNetcodeError(NetcodeManagement.Error error)
		{
			if (area != MenuErrorArea.Connection) return;
			string key = error.kind switch
			{
				NetcodeManagement.ErrorKind.VersionMismatch => "build",
				NetcodeManagement.ErrorKind.ServicesUnavailable => "relay",
				NetcodeManagement.ErrorKind.DirectNeedsWifi => "wifi-off",
				_ => "join"
			};
			Show(LocalizedError("ConnectionMenu", $"error.{key}-title", $"error.{key}-details",
				error.hostVersion, error.clientVersion));
		}

		private void OnAlignmentError(Maps.SpaceManager.AlignmentError error)
		{
			MenuErrorArea errorArea = error == Maps.SpaceManager.AlignmentError.RequestRejected
				? MenuErrorArea.Game : MenuErrorArea.Connection;
			if (area != errorArea) return;
			string key = error switch
			{
				Maps.SpaceManager.AlignmentError.SharingFailed => "share",
				Maps.SpaceManager.AlignmentError.SharingUnsupported => "anchors",
				_ => "alignment"
			};
			Show(LocalizedError("Map", $"error.{key}-title", $"error.{key}-details",
				MenuCopy.Get("Map", "alignment.request-rejected")));
		}

		public void Dispose()
		{
			Maps.SpaceManager.AlignmentErrorRaised -= OnAlignmentError;
			NetcodeManagement.ErrorRaised -= OnNetcodeError;
			Unbind();
		}
	}
}
