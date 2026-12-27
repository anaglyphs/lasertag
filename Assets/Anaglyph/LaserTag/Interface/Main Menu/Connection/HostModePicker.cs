using System;
using System.Collections.Generic;
using Anaglyph.Menu;
using Anaglyph.VariableObjects;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;
using Protocol = Anaglyph.Netcode.NetcodeManagement.Protocol;

namespace Anaglyph.LaserTag.Interface
{
	/// <summary>
	/// Starts the chosen host mode or explains why it is unavailable.
	/// </summary>
	internal sealed class HostModePicker
	{
		private const string Table = "ConnectionMenu";
		private const string WifiOffReasonKey = "host-mode.blocked.wifi-off";
		private const string BluetoothOffReasonKey = "host-mode.blocked.bluetooth";

		private readonly IntObject savedMode;
		private readonly Action<Protocol> host;
		private readonly Action<Alert> showAlert;
		private readonly Dictionary<Protocol, Button> buttons = new();
		private readonly Dictionary<Protocol, string> unusableReasonKeys = new();

		public HostModePicker(VisualElement root, UIEventBindings bindings, IntObject savedMode, bool directSupported,
			Action<Protocol> host, Action<Alert> showAlert)
		{
			this.savedMode = savedMode;
			this.showAlert = showAlert;
			this.host = host;

			BindButton(root, bindings, Protocol.Direct, directSupported);
			BindButton(root, bindings, Protocol.LAN);
			BindButton(root, bindings, Protocol.UnityService, supported: false);
		}

		internal static string ButtonName(Protocol mode) => "host-mode-" + Key(mode);

		private void BindButton(VisualElement root, UIEventBindings bindings, Protocol mode, bool supported = true)
		{
			Button button = Require<Button>(root, ButtonName(mode));
			button.style.display = supported ? DisplayStyle.Flex : DisplayStyle.None;
			if (!supported) return;

			buttons[mode] = button;
			bindings.Click(button, () => HandleChoice(mode));
		}

		public void Refresh(bool wifiOn, bool hasLocalNetwork, bool hasFullInternet, bool bluetoothOn)
		{
			unusableReasonKeys.Clear();
			if (!wifiOn) unusableReasonKeys[Protocol.Direct] = WifiOffReasonKey;
			else if (!bluetoothOn) unusableReasonKeys[Protocol.Direct] = BluetoothOffReasonKey;
			if (!hasLocalNetwork) unusableReasonKeys[Protocol.LAN] = wifiOn ? "host-mode.blocked.wifi" : WifiOffReasonKey;
			if (!hasFullInternet) unusableReasonKeys[Protocol.UnityService] = "host-mode.blocked.internet";

			foreach ((Protocol mode, Button button) in buttons)
			{
				bool usable = !unusableReasonKeys.TryGetValue(mode, out string reasonKey);
				button.EnableInClassList("host-mode--unusable", !usable);
				string status = usable ? $"host-mode.{Key(mode)}.tagline" : reasonKey;
				button.Q<Label>(className: "host-mode__status").SetBinding("text", MenuCopy.String(Table, status));
			}
		}

		private bool IsUsable(Protocol mode) => buttons.ContainsKey(mode) && !unusableReasonKeys.ContainsKey(mode);

		private void HandleChoice(Protocol mode)
		{
			if (IsUsable(mode))
			{
				savedMode.Value = (int)mode;
				host(mode);
				return;
			}

			string reasonKey = unusableReasonKeys[mode];
			showAlert(MenuAlerts.LocalizedError(Table, reasonKey, reasonKey + ".details"));
		}

		private static string Key(Protocol mode) => mode switch
		{
			Protocol.Direct => "direct",
			Protocol.UnityService => "relay",
			_ => "lan"
		};
	}
}
