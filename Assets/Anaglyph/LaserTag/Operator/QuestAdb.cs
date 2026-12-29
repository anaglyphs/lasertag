using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Anaglyph.Updates;
using UnityEngine;

namespace Anaglyph.LaserTag.Operator
{
	/// <summary>Discovers Quest headsets and runs one ADB client per installation.</summary>
	public sealed class QuestAdb
	{
		public readonly struct Headset
		{
			public readonly string address;
			public readonly string serial;
			public readonly string model;

			public Headset(string address, string serial, string model)
			{
				this.address = address;
				this.serial = serial;
				this.model = model;
			}
		}

		private const string toolsVersion = "37.0.3";
		private const int MaxWirelessQueries = 4;
		private static string Binary => Application.platform is RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor
			? "adb.exe" : "adb";
		private static string ToolsFolder => Path.Combine(Application.persistentDataPath, "Quest", $"platform-tools-{toolsVersion}");
		private readonly string executable;
		public bool HasUnavailableDevices { get; private set; }

		private QuestAdb(string executable) => this.executable = executable;

		public static async Awaitable<QuestAdb> FindAsync(CancellationToken token)
		{
			HashSet<string> checkedPaths = new(Path.DirectorySeparatorChar == '\\'
				? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			foreach (string directory in SearchDirectories())
			{
				token.ThrowIfCancellationRequested();
				if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory))
					continue;

				string path = Path.Combine(directory, Binary);
				if (!checkedPaths.Add(path) || !File.Exists(path)) continue;
				QuestAdb candidate = new(path);
				if (await candidate.ReportsVersionAsync(token)) return candidate;
			}
			return null;
		}

		private async Awaitable<bool> ReportsVersionAsync(CancellationToken token)
		{
			try
			{
				string version = await RunAsync("version", 10, token);
				return version.StartsWith("Android Debug Bridge version", StringComparison.Ordinal);
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or TimeoutException)
			{
				return false;
			}
		}

		private static IEnumerable<string> SearchDirectories()
		{
			yield return ToolsFolder;
			yield return Path.Combine(Path.GetDirectoryName(Application.dataPath), "platform-tools");
			foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
				yield return directory.Trim('"');

			string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			foreach (string sdk in new[]
			{
				Environment.GetEnvironmentVariable("ANDROID_HOME"),
				Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
				Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"),
				Path.Combine(home, "Android", "Sdk"),
				Path.Combine(home, "Library", "Android", "sdk")
			})
				if (!string.IsNullOrEmpty(sdk))
					yield return Path.Combine(sdk, "platform-tools");
		}

		public static async Awaitable InstallToolsAsync(Action<float> progress, CancellationToken token)
		{
			(string platform, string digest) = Application.platform switch
			{
				RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor =>
					("win", "sha256:89d108360a3bf2924d3bea837239edaccc22fd6ff5befd3787c4348a9fe4f09d"),
				RuntimePlatform.LinuxPlayer or RuntimePlatform.LinuxEditor =>
					("linux", "sha256:214548146cadb2ca3508143d8a1d4be4c59de5bb837253e3ede89ed74cf450d1"),
				RuntimePlatform.OSXPlayer or RuntimePlatform.OSXEditor =>
					("darwin", "sha256:df21339b9371fef9b19264404338dc686f59a88a1dce634b963da344909001d6"),
				_ => throw new PlatformNotSupportedException("ADB requires a desktop operator.")
			};

			string url = $"https://dl.google.com/android/repository/platform-tools_r{toolsVersion}-{platform}.zip";
			string staging = ToolsFolder + "-" + Guid.NewGuid().ToString("N");
			string archive = Path.Combine(staging, "platform-tools.zip");
			Directory.CreateDirectory(staging);
			try
			{
				await ReleaseDownload.DownloadVerifiedAsync(url, archive, digest, progress, token);
				string binary = Binary;
				await Awaitable.BackgroundThreadAsync();
				try
				{
					ExtractAdb(archive, staging, platform, binary);
					File.Delete(archive);
				}
				finally
				{
					await Awaitable.MainThreadAsync();
				}

				QuestAdb candidate = new(Path.Combine(staging, binary));
				if (!await candidate.ReportsVersionAsync(token))
					throw new InvalidDataException("ADB did not report its version.");

				token.ThrowIfCancellationRequested();
				ReplaceManagedTools(staging, ToolsFolder);
			}
			finally
			{
				if (Directory.Exists(staging))
					Directory.Delete(staging, true);
			}
		}

		private static void ReplaceManagedTools(string staging, string destination)
		{
			string backup = staging + ".old";
			if (Directory.Exists(destination)) Directory.Move(destination, backup);
			try
			{
				Directory.Move(staging, destination);
			}
			catch
			{
				if (Directory.Exists(backup) && !Directory.Exists(destination)) Directory.Move(backup, destination);
				throw;
			}
			if (!Directory.Exists(backup)) return;
			try { Directory.Delete(backup, true); }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				UnityEngine.Debug.LogWarning($"Could not remove previous ADB installation at {backup}: {error.Message}");
			}
		}

		private static void ExtractAdb(string archive, string staging, string platform, string binary)
		{
			using ZipArchive zip = ZipFile.OpenRead(archive);
			void Extract(string name)
			{
				ZipArchiveEntry entry = zip.GetEntry("platform-tools/" + name)
					?? throw new InvalidDataException($"Platform-Tools is missing {name}.");
				entry.ExtractToFile(Path.Combine(staging, name));
			}

			Extract(binary);
			Extract("NOTICE.txt");
			if (platform == "win")
			{
				Extract("AdbWinApi.dll");
				Extract("AdbWinUsbApi.dll");
				return;
			}

			Directory.CreateDirectory(Path.Combine(staging, "lib64"));
			Extract(platform == "linux" ? "lib64/libc++.so" : "lib64/libc++.dylib");
			using Process chmod = Process.Start(new ProcessStartInfo("/bin/chmod", "755 adb")
			{
				WorkingDirectory = staging,
				UseShellExecute = false
			});
			chmod.WaitForExit();
			if (chmod.ExitCode != 0)
				throw new IOException("Could not make ADB executable.");
		}

		public async Awaitable<List<Headset>> DiscoverAsync(CancellationToken token)
		{
			string devices = await RunAsync("devices -l", 15, token);
			HasUnavailableDevices = Regex.IsMatch(devices, @"(?m)^\S+\s+(unauthorized|offline|no permissions)\b");
			Dictionary<string, Headset> headsets = new();
			Queue<(string address, string model)> wireless = new();
			foreach (string line in devices.Split('\n'))
			{
				Match device = Regex.Match(line, @"^([\w.:\[\]%-]+)\s+device\s+.*\bmodel:((?:(?:Meta|Oculus)_)?Quest(?:_[\w-]+)*)(?=\s|$)");
				if (!device.Success)
					continue;

				string address = device.Groups[1].Value;
				string model = device.Groups[2].Value.Replace('_', ' ');
				if (address.Contains(':') || address.Contains("_adb-tls-connect"))
					wireless.Enqueue((address, model));
				else headsets[address] = new Headset(address, address, model);
			}

			// ADB calls run off-thread. Workers take the next address and merge results back on the main thread.
			Awaitable[] queries = new Awaitable[Math.Min(wireless.Count, MaxWirelessQueries)];
			for (int i = 0; i < queries.Length; i++) queries[i] = ResolveWirelessAsync(wireless, headsets, token);
			foreach (Awaitable query in queries) await query;
			return new List<Headset>(headsets.Values);
		}

		private async Awaitable ResolveWirelessAsync(Queue<(string address, string model)> wireless,
			Dictionary<string, Headset> headsets, CancellationToken token)
		{
			while (wireless.TryDequeue(out (string address, string model) device))
			{
				try
				{
					string serial = await RunAsync($"-s {device.address} shell getprop ro.serialno", 10, token);
					if (string.IsNullOrEmpty(serial)) HasUnavailableDevices = true;
					else if (!headsets.ContainsKey(serial))
						headsets.Add(serial, new Headset(device.address, serial, device.model));
				}
				catch (Exception error) when (error is IOException or TimeoutException or Win32Exception)
				{
					HasUnavailableDevices = true;
				}
			}
		}

		public async Awaitable InstallAsync(Headset headset, string apk, CancellationToken token)
		{
			string target = $"-s {headset.address}";
			string serial = await RunAsync($"{target} shell getprop ro.serialno", 10, token);
			if (serial != headset.serial || string.IsNullOrEmpty(serial))
				throw new IOException($"ADB device changed at {headset.address}.");

			string result = await RunAsync($"{target} install -r \"{apk}\"", 300, token);
			if (!result.EndsWith("Success", StringComparison.Ordinal))
				throw new IOException(result);
		}

		private async Awaitable<string> RunAsync(string arguments, int timeoutSeconds, CancellationToken token)
		{
			await Awaitable.BackgroundThreadAsync();
			try
			{
				token.ThrowIfCancellationRequested();
				using Process process = Process.Start(new ProcessStartInfo(executable, arguments)
				{
					CreateNoWindow = true,
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true
				});
				using CancellationTokenRegistration stop = token.Register(() => Stop(process));
				Task<string> output = process.StandardOutput.ReadToEndAsync();
				Task<string> error = process.StandardError.ReadToEndAsync();
				if (!process.WaitForExit(timeoutSeconds * 1000))
				{
					Stop(process);
					throw new TimeoutException("ADB timed out.");
				}

				string stdout = (await output).Trim();
				string stderr = (await error).Trim();
				token.ThrowIfCancellationRequested();
				if (process.ExitCode != 0)
					throw new IOException(string.IsNullOrEmpty(stderr) ? stdout : stderr);

				return stdout;
			}
			finally
			{
				await Awaitable.MainThreadAsync();
				token.ThrowIfCancellationRequested();
			}
		}

		private static void Stop(Process process)
		{
			try { process.Kill(); }
			catch (InvalidOperationException) { }
			catch (Win32Exception) { }
		}
	}
}
