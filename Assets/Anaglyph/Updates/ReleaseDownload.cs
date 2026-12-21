using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace Anaglyph.Updates
{
	/// <summary>Streams release files to disk and checks their SHA-256 digests off the main thread.</summary>
	public static class ReleaseDownload
	{
		public static async Awaitable DownloadVerifiedAsync(string url, string path, string digest,
			Action<float> progress, CancellationToken token)
		{
			await DownloadAsync(url, path, progress, token);
			if (!await MatchesDigestAsync(path, digest, token))
				throw new InvalidDataException($"SHA-256 verification failed for {Path.GetFileName(path)}.");
		}

		public static async Awaitable<bool> MatchesDigestAsync(string path, string digest, CancellationToken token)
		{
			await Awaitable.BackgroundThreadAsync();
			try
			{
				using SHA256 sha = SHA256.Create();
				using FileStream file = File.OpenRead(path);
				string hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
				return string.Equals(digest, "sha256:" + hash, StringComparison.OrdinalIgnoreCase);
			}
			finally
			{
				await Awaitable.MainThreadAsync();
				token.ThrowIfCancellationRequested();
			}
		}

		public static async Awaitable DownloadAsync(string url, string path, Action<float> progress, CancellationToken token)
		{
			using UnityWebRequest request = new(url, UnityWebRequest.kHttpVerbGET);
			request.downloadHandler = new DownloadHandlerFile(path) { removeFileOnAbort = true };
			request.SetRequestHeader("User-Agent", "Anaglyph-Updater");
			request.timeout = 600;
			await SendAsync(request, token, progress);
		}

		public static async Awaitable SendAsync(UnityWebRequest request, CancellationToken cancellationToken,
			Action<float> progress = null)
		{
			cancellationToken.ThrowIfCancellationRequested();
			using CancellationTokenRegistration abortOnCancel = cancellationToken.Register(request.Abort);
			UnityWebRequestAsyncOperation sending = request.SendWebRequest();
			if (progress == null)
				await sending;
			else
				while (!sending.isDone)
				{
					cancellationToken.ThrowIfCancellationRequested();
					progress(request.downloadProgress);
					await Awaitable.NextFrameAsync(cancellationToken);
				}
			cancellationToken.ThrowIfCancellationRequested();
			if (request.result != UnityWebRequest.Result.Success)
				throw new IOException($"{request.url}: {request.error}");
		}
	}
}
