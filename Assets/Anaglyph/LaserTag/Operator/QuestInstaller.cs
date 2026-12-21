using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Anaglyph.Menu;
using Anaglyph.Netcode;
using Anaglyph.Updates;
using UnityEngine;
using UnityEngine.UIElements;
using static Anaglyph.Menu.UIQuery;

namespace Anaglyph.LaserTag.Operator
{
	/// <summary>Installs this operator's Quest build on selected ADB headsets.</summary>
	public sealed class QuestInstaller : IDisposable
	{
		private readonly NavPage page;
		private readonly Button refresh;
		private readonly VisualElement setup;
		private readonly Button tools;
		private readonly Button license;
		private readonly Button install;
		private readonly Label status;
		private readonly VisualElement devices;
		private readonly GitHubReleaseUpdater releases;
		private readonly CancellationTokenSource cancellation = new();
		private readonly List<(QuestAdb.Headset headset, Toggle selected, Label result)> rows = new();
		private readonly int buildNumber;
		private QuestAdb adb;
		private bool busy;

		public QuestInstaller(NavPage page, GitHubReleaseUpdater releases)
		{
			this.page = page;
			this.releases = releases;
			refresh = Require<Button>(page, "quest-refresh");
			setup = Require<VisualElement>(page, "quest-setup");
			tools = Require<Button>(setup, "quest-tools");
			license = Require<Button>(setup, "quest-license");
			install = Require<Button>(page, "quest-install");
			status = Require<Label>(page, "quest-status");
			devices = Require<VisualElement>(page, "quest-devices");
			install.SetEnabled(false);
			if (!int.TryParse(NetcodeManagement.BuildNumber, out buildNumber) || buildNumber <= 0)
			{
				refresh.SetEnabled(false);
				install.style.display = DisplayStyle.None;
				ShowStatus("quest.no-build");
				return;
			}

			refresh.SetEnabled(true);
			setup.SetEnabled(true);
			devices.SetEnabled(true);
			install.SetBinding("text", MenuCopy.String("OperatorMenu", "quest.install", buildNumber));
			page.NavigatingHere += HandleNavigatingHere;
			Application.focusChanged += HandleFocusChanged;
			refresh.clicked += Refresh;
			tools.clicked += InstallAdb;
			license.clicked += OpenLicense;
			install.clicked += Install;
			devices.RegisterCallback<ChangeEvent<bool>>(HandleSelection);
			if (page.ParentView?.CurrentPage == page)
				Refresh();
		}

		public void Dispose()
		{
			page.NavigatingHere -= HandleNavigatingHere;
			Application.focusChanged -= HandleFocusChanged;
			refresh.clicked -= Refresh;
			tools.clicked -= InstallAdb;
			license.clicked -= OpenLicense;
			install.clicked -= Install;
			devices.UnregisterCallback<ChangeEvent<bool>>(HandleSelection);
			cancellation.Cancel();
			cancellation.Dispose();
			devices.Clear();
		}

		private void HandleNavigatingHere()
		{
			if (rows.Count == 0)
				Refresh();
		}

		private void HandleFocusChanged(bool focused)
		{
			if (focused && page.ParentView?.CurrentPage == page && adb == null)
				Refresh();
		}

		private void HandleSelection(ChangeEvent<bool> change) => UpdateInstallButton();

		private void UpdateInstallButton() => install.SetEnabled(!busy && rows.Exists(row => row.selected.value));

		private void ShowStatus(string key, params object[] arguments)
		{
			status.style.display = key == null ? DisplayStyle.None : DisplayStyle.Flex;
			if (key != null)
				status.SetBinding("text", MenuCopy.String("OperatorMenu", key, arguments));
		}

		private void Refresh() => RunAsync(DiscoverAsync).RunUntilCancelled();

		private static void OpenLicense() => Application.OpenURL("https://developer.android.com/studio/terms");

		private void InstallAdb() => RunAsync(InstallAdbAsync).RunUntilCancelled();

		private void Install() => RunAsync(InstallSelectedAsync).RunUntilCancelled();

		private async Awaitable RunAsync(Func<CancellationToken, Awaitable> operation)
		{
			if (busy)
				return;

			busy = true;
			refresh.SetEnabled(false);
			setup.SetEnabled(false);
			install.SetEnabled(false);
			devices.SetEnabled(false);
			CancellationToken token = cancellation.Token;
			try
			{
				await operation(token);
			}
			catch (Exception error) when (error is not OperationCanceledException && !token.IsCancellationRequested)
			{
				ShowStatus("quest.error", error.Message);
			}
			finally
			{
				if (!token.IsCancellationRequested)
				{
					busy = false;
					refresh.SetEnabled(true);
					setup.SetEnabled(true);
					devices.SetEnabled(true);
					UpdateInstallButton();
				}
			}
		}

		private async Awaitable InstallAdbAsync(CancellationToken token)
		{
			if (QuestAdb.Find() == null)
			{
				ShowStatus("quest.downloading-adb", 0);
				await QuestAdb.InstallToolsAsync(
					ReportPercent(percent => ShowStatus("quest.downloading-adb", percent)), token);
			}
			await DiscoverAsync(token);
		}

		private async Awaitable DiscoverAsync(CancellationToken token)
		{
			HashSet<string> deselected = new();
			foreach ((QuestAdb.Headset headset, Toggle selected, Label _) in rows)
				if (!selected.value)
					deselected.Add(headset.serial);

			rows.Clear();
			devices.Clear();
			adb = QuestAdb.Find();
			setup.style.display = adb == null ? DisplayStyle.Flex : DisplayStyle.None;
			install.style.display = adb == null ? DisplayStyle.None : DisplayStyle.Flex;
			if (adb == null)
			{
				ShowStatus(null);
				return;
			}

			ShowStatus("quest.scanning");
			List<QuestAdb.Headset> headsets = await adb.DiscoverAsync(token);
			foreach (QuestAdb.Headset headset in headsets)
			{
				Toggle selected = new()
				{
					text = $"{headset.model} · {headset.serial}",
					value = !deselected.Contains(headset.serial)
				};
				Label result = new() { enableRichText = false };
				result.AddToClassList("body-copy");
				result.style.display = DisplayStyle.None;
				devices.Add(selected);
				devices.Add(result);
				rows.Add((headset, selected, result));
			}
			ShowStatus(adb.HasUnavailableDevices ? "quest.unavailable" :
				rows.Count == 0 ? "quest.no-devices" : "quest.notice");
		}

		private static Action<float> ReportPercent(Action<int> report)
		{
			int percent = -1;
			return progress =>
			{
				int next = Mathf.RoundToInt(progress * 100);
				if (next == percent)
					return;
				percent = next;
				report(percent);
			};
		}

		private async Awaitable InstallSelectedAsync(CancellationToken token)
		{
			ShowStatus("quest.checking");
			string path = Path.Combine(Application.persistentDataPath, "Quest", $"Lasertag-Quest-{buildNumber}.apk");
			string apk = await releases.GetCachedAssetAsync(buildNumber, path,
				ReportPercent(percent => ShowStatus("update.downloading", buildNumber, percent)), token);

			token.ThrowIfCancellationRequested();
			ShowStatus(null);
			List<Awaitable> installs = new();
			foreach ((QuestAdb.Headset headset, Toggle selected, Label result) in rows)
				if (selected.value)
					installs.Add(InstallOneAsync(headset, selected, result, apk, token));

			foreach (Awaitable pending in installs)
				await pending;
		}

		private async Awaitable InstallOneAsync(QuestAdb.Headset headset, Toggle selected, Label result, string apk,
			CancellationToken token)
		{
			result.style.display = DisplayStyle.Flex;
			result.SetBinding("text", MenuCopy.String("OperatorMenu", "quest.installing"));
			try
			{
				await adb.InstallAsync(headset, apk, token);
				selected.SetValueWithoutNotify(false);
				result.SetBinding("text", MenuCopy.String("OperatorMenu", "quest.installed", buildNumber));
			}
			catch (Exception error) when (error is not OperationCanceledException && !token.IsCancellationRequested)
			{
				result.SetBinding("text", MenuCopy.String("OperatorMenu", "quest.failed", error.Message));
			}
		}
	}
}
