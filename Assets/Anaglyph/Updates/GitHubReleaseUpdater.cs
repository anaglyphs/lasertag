using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;
using Debug = UnityEngine.Debug;

namespace Anaglyph.Updates
{
	/// <summary>
	/// Updates a desktop player from zipped builds attached to GitHub releases tagged
	/// "{tagPrefix}{build number}". The zip holds the player folder's contents.
	/// A helper waits for the player to exit before swapping in the staged build.
	/// </summary>
	public class GitHubReleaseUpdater
	{
		public readonly struct Release
		{
			public readonly int buildNumber;
			public readonly string pageUrl;
			public readonly string zipUrl;
			public readonly string zipDigest;
			public bool CanVerify => zipDigest?.Length == "sha256:".Length + 64 &&
				zipDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase);

			public Release(int buildNumber, string pageUrl, string zipUrl, string zipDigest)
			{
				this.buildNumber = buildNumber;
				this.pageUrl = pageUrl;
				this.zipUrl = zipUrl;
				this.zipDigest = zipDigest;
			}
		}

		private readonly string repository;
		private readonly string tagPrefix;
		private readonly string zipNamePrefix;

		public GitHubReleaseUpdater(string repository, string tagPrefix, string zipNamePrefix)
		{
			this.repository = repository;
			this.tagPrefix = tagPrefix;
			this.zipNamePrefix = zipNamePrefix;
		}

		public static bool PlatformCanInstall =>
			!Application.isEditor && Application.platform is RuntimePlatform.WindowsPlayer or RuntimePlatform.LinuxPlayer;

		public static string InstallFolder => Path.GetDirectoryName(Application.dataPath);

		public static bool InstallFolderIsWritable()
		{
			try
			{
				string probe = Path.Combine(InstallFolder, Path.GetRandomFileName());
				using FileStream file = new(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
					1, FileOptions.DeleteOnClose);
				return true;
			}
			catch (Exception)
			{
				return false;
			}
		}

		/// <summary>The highest-numbered release with a zip for this platform, if newer than currentBuildNumber.</summary>
		public async Awaitable<Release?> FindNewerReleaseAsync(int currentBuildNumber, CancellationToken cancellationToken)
		{
			using UnityWebRequest request = UnityWebRequest.Get($"https://api.github.com/repos/{repository}/releases?per_page=50");
			request.SetRequestHeader("Accept", "application/vnd.github+json");
			request.SetRequestHeader("User-Agent", "Anaglyph-Updater");
			await ReleaseDownload.SendAsync(request, cancellationToken);

			ReleaseList list = JsonUtility.FromJson<ReleaseList>($"{{\"items\":{request.downloadHandler.text}}}");
			Release? newest = null;
			foreach (ReleaseJson release in list.items)
			{
				if (release.draft || !release.tag_name.StartsWith(tagPrefix, StringComparison.Ordinal) ||
				    !int.TryParse(release.tag_name.Substring(tagPrefix.Length), out int buildNumber) ||
				    release.tag_name != tagPrefix + buildNumber ||
				    buildNumber <= (newest?.buildNumber ?? currentBuildNumber))
					continue;

				string name = $"{zipNamePrefix}{buildNumber}.zip";
				AssetJson asset = Array.Find(release.assets, item => item.name == name);
				if (asset != null)
					newest = new Release(buildNumber, release.html_url, asset.browser_download_url, asset.digest);
			}

			return newest;
		}

		public async Awaitable<string> GetCachedAssetAsync(int buildNumber, string path, Action<float> downloadProgress,
			CancellationToken cancellationToken)
		{
			string checksumPath = path + ".sha256";
			if (File.Exists(path) && File.Exists(checksumPath) &&
			    await ReleaseDownload.MatchesDigestAsync(path, File.ReadAllText(checksumPath), cancellationToken))
				return path;

			string tag = tagPrefix + buildNumber;
			string name = Path.GetFileName(path);
			using UnityWebRequest request = UnityWebRequest.Get(
				$"https://api.github.com/repos/{repository}/releases/tags/{Uri.EscapeDataString(tag)}");
			request.timeout = 30;
			request.SetRequestHeader("User-Agent", "Anaglyph-Updater");
			try
			{
				await ReleaseDownload.SendAsync(request, cancellationToken);
			}
			catch (IOException) when (request.responseCode == 404)
			{
				throw new FileNotFoundException($"No GitHub release for build {buildNumber}.");
			}
			ReleaseJson release = JsonUtility.FromJson<ReleaseJson>(request.downloadHandler.text);
			AssetJson asset = Array.Find(release.assets, item => item.name == name);
			if (release.draft || release.tag_name != tag || asset == null)
				throw new FileNotFoundException($"No {name} on {tag}.");
			if (asset.digest == null || !asset.digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"Missing SHA-256 checksum for {name}.");

			Directory.CreateDirectory(Path.GetDirectoryName(path));
			string partial = path + ".part";
			try
			{
				await ReleaseDownload.DownloadVerifiedAsync(asset.browser_download_url, partial, asset.digest,
					downloadProgress, cancellationToken);
				File.Delete(path);
				File.Move(partial, path);
				File.WriteAllText(checksumPath, asset.digest);
				return path;
			}
			finally
			{
				File.Delete(partial);
			}
		}

		public async Awaitable InstallAndRestartAsync(Release release, string playerAssembly, Action<float> downloadProgress,
			CancellationToken cancellationToken)
		{
			if (!PlatformCanInstall)
				throw new PlatformNotSupportedException("Only Windows and Linux players can install updates.");
			if (!release.CanVerify)
				throw new InvalidDataException($"Missing SHA-256 checksum for build {release.buildNumber}.");

			using Process player = Process.GetCurrentProcess();
			string executable = Path.GetFileName(player.MainModule.FileName);
			string data = Path.GetFileName(Application.dataPath);
			bool windows = Application.platform == RuntimePlatform.WindowsPlayer;
			string installFolder = InstallFolder;
			// Both swaps and rollback must be renames on the install volume.
			string updateFolder = Path.Combine(installFolder, ".anaglyph-update-" + Guid.NewGuid().ToString("N"));
			string zipPath = Path.Combine(updateFolder, $"{release.buildNumber}.zip");
			string stagingFolder = Path.Combine(updateFolder, "ready");
			try
			{
				Directory.CreateDirectory(stagingFolder);
				Directory.CreateDirectory(Path.Combine(updateFolder, "previous"));
				await ReleaseDownload.DownloadVerifiedAsync(release.zipUrl, zipPath, release.zipDigest,
					downloadProgress, cancellationToken);

				string[] entries;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					ExtractInto(zipPath, stagingFolder, cancellationToken);
					entries = PlayerEntries(stagingFolder, installFolder, data, executable, playerAssembly, windows);
					File.Delete(zipPath);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}

				cancellationToken.ThrowIfCancellationRequested();
				StartSwapScript(updateFolder, installFolder, executable, entries, player.Id, windows);
			}
			catch
			{
				if (Directory.Exists(updateFolder)) Directory.Delete(updateFolder, true);
				throw;
			}
			Application.Quit();
		}

		private static string[] PlayerEntries(string staging, string install, string data, string executable, string playerAssembly, bool windows)
		{
			bool HasFile(string relative)
			{
				FileInfo file = new(Path.Combine(staging, relative));
				return file.Exists && file.Length > 0;
			}

			string runtime = windows ? Path.Combine("MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll")
				: Path.Combine(data, "MonoBleedingEdge", "x86_64", "libmonobdwgc-2.0.so");
			if (!File.Exists(Path.Combine(install, executable)) ||
				!HasFile(executable) || !HasFile(windows ? "UnityPlayer.dll" : "UnityPlayer.so") ||
				!HasFile(Path.Combine(data, "globalgamemanagers")) ||
				!HasFile(Path.Combine(data, "Managed", playerAssembly)) ||
				!HasFile(Path.Combine(data, "Managed", "UnityEngine.CoreModule.dll")) ||
				!HasFile(runtime))
				throw new InvalidDataException("The update does not contain a complete desktop player.");

			string[] entries = Array.ConvertAll(Directory.GetFileSystemEntries(staging), path => Path.GetFileName(path));
			foreach (string name in entries)
			{
				string existing = Path.Combine(install, name);
				bool folder = name == data || windows && name is ("MonoBleedingEdge" or "D3D12");
				if (Directory.Exists(Path.Combine(staging, name)) != folder)
					throw new InvalidDataException($"Unexpected player layout at {name}.");
				if (!File.Exists(existing) && !Directory.Exists(existing)) continue;
				FileAttributes expected = folder ? FileAttributes.Directory : 0;
				if ((File.GetAttributes(existing) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != expected)
					throw new InvalidDataException($"Cannot safely replace {name}.");
			}
			return entries;
		}

		private static void ExtractInto(string zipPath, string folder, CancellationToken token)
		{
			string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
			using ZipArchive archive = ZipFile.OpenRead(zipPath);
			foreach (ZipArchiveEntry entry in archive.Entries)
			{
				token.ThrowIfCancellationRequested();
				string destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
				if (!destination.StartsWith(root, StringComparison.Ordinal))
					throw new InvalidDataException($"The update has an entry outside its folder: {entry.FullName}");

				if (entry.FullName.EndsWith("/"))
				{
					Directory.CreateDirectory(destination);
					continue;
				}

				Directory.CreateDirectory(Path.GetDirectoryName(destination));
				using Stream source = entry.Open();
				using FileStream target = new(destination, FileMode.CreateNew, FileAccess.Write);
				source.CopyTo(target);
				if (target.Length != entry.Length) throw new InvalidDataException($"Incomplete file: {entry.FullName}");
			}
		}

		private static void StartSwapScript(string updateFolder, string installFolder, string executable,
			string[] entries, int processId, bool windows)
		{
			string folder = Path.GetFileName(updateFolder);
			ProcessStartInfo start;
			if (windows)
			{
				string names = string.Join(", ", Array.ConvertAll(entries, PowerShellQuote));
				File.WriteAllText(Path.Combine(updateFolder, "install.ps1"), $@"
$ErrorActionPreference = 'Stop'
$live = {PowerShellQuote(installFolder)}
$ready = Join-Path $PSScriptRoot 'ready'
$previous = Join-Path $PSScriptRoot 'previous'
$installed = @()
function Move-PlayerItem($from, $to, $name) {{
    $source = Join-Path $from $name
    $target = Join-Path $to $name
    if ([IO.Directory]::Exists($source)) {{ [IO.Directory]::Move($source, $target) }}
    else {{ [IO.File]::Move($source, $target) }}
}}
Wait-Process -Id {processId} -ErrorAction SilentlyContinue
try {{
    foreach ($name in @({names})) {{
        if (Test-Path -LiteralPath (Join-Path $live $name)) {{ Move-PlayerItem $live $previous $name }}
        Move-PlayerItem $ready $live $name
        $installed += $name
    }}
    Start-Process -FilePath (Join-Path $live {PowerShellQuote(executable)}) -WorkingDirectory $live
}} catch {{
    $failure = $_
    foreach ($name in $installed) {{
        try {{ Move-PlayerItem $live $ready $name }} catch {{ $failure = @($failure, $_) }}
    }}
    foreach ($item in (Get-ChildItem -LiteralPath $previous -Force)) {{
        try {{ Move-PlayerItem $previous $live $item.Name }} catch {{ $failure = @($failure, $_) }}
    }}
    $failure | Out-File -LiteralPath (Join-Path $PSScriptRoot 'update.log')
    exit 1
}}
Remove-Item -LiteralPath $PSScriptRoot -Recurse -Force
", new UTF8Encoding(true));
				start = new ProcessStartInfo("powershell.exe",
					$"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File .\\{folder}\\install.ps1");
			}
			else
			{
				string names = string.Join(" ", Array.ConvertAll(entries, ShellQuote));
				File.WriteAllText(Path.Combine(updateFolder, "install.sh"), $@"set -eu
live={ShellQuote(installFolder)}
update={ShellQuote(updateFolder)}
ready=""$update/ready""
previous=""$update/previous""
exec >""$update/update.log"" 2>&1
chmod +x ""$ready""/{ShellQuote(executable)}
while kill -0 {processId} 2>/dev/null; do sleep 0.2; done
rollback() {{
    trap - EXIT
    set +e
    for name in ""$@""; do mv -T -- ""$live/$name"" ""$ready/$name""; done
    for name in {names}; do
        if [ -e ""$previous/$name"" ] || [ -L ""$previous/$name"" ]; then
            mv -T -- ""$previous/$name"" ""$live/$name""
        fi
    done
    exit 1
}}
set --
trap 'rollback ""$@""' EXIT
for name in {names}; do
    if [ -e ""$live/$name"" ] || [ -L ""$live/$name"" ]; then mv -T -- ""$live/$name"" ""$previous/$name""; fi
    mv -T -- ""$ready/$name"" ""$live/$name""
    set -- ""$@"" ""$name""
done
trap - EXIT
nohup ""$live""/{ShellQuote(executable)} >/dev/null 2>&1 &
rm -rf -- ""$update""
");
				start = new ProcessStartInfo("/bin/sh", $"./{folder}/install.sh");
			}

			start.WorkingDirectory = installFolder;
			start.UseShellExecute = false;
			start.CreateNoWindow = true;
			using Process helper = Process.Start(start) ?? throw new IOException("Could not start the update helper.");
			Debug.Log($"[{nameof(GitHubReleaseUpdater)}] Installing from {updateFolder}");
		}

		private static string PowerShellQuote(string text) => "'" + text.Replace("'", "''") + "'";

		private static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

		[Serializable] private class ReleaseList { public ReleaseJson[] items; }

		[Serializable]
		private class ReleaseJson
		{
			public string tag_name;
			public string html_url;
			public bool draft;
			public AssetJson[] assets;
		}

		[Serializable]
		private class AssetJson
		{
			public string name;
			public string browser_download_url;
			public string digest;
		}
	}
}
