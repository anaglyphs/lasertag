using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Unity.Collections;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Anaglyph.Recording
{
	/// <summary>
	/// Records a render texture, what an AudioListener hears and, if allowed, the microphone into a
	/// video file in the device's photo library. The game and the microphone are separate audio
	/// tracks. The file has the texture's size; frames are taken at a steady rate however fast the
	/// game draws.
	/// </summary>
	public sealed class VideoRecorder : MonoBehaviour
	{
		private const int MaxFramesBeingRead = 3;
		private const int MaxConsecutiveReadbackErrors = 2 * MaxFramesBeingRead;
		private const double ReadbackTimeoutSeconds = 2;
		private const int AudioScratchSeconds = 2;
		private const double DrainSeconds = 0.5, SaveTimeoutSeconds = 45;
		private static string RecordingFolder => Path.Combine(Application.persistentDataPath, "Recordings");
		private static readonly ProfilerMarker ReadbackMarker = new("VideoRecorder.RequestFrame");
		private static readonly ProfilerMarker BackloggedMarker = new("VideoRecorder.SkipBusy");
		private static readonly ProfilerMarker DroppedMarker = new("VideoRecorder.DropFrame");

		public static bool IsSupported =>
			Application.platform is RuntimePlatform.IPhonePlayer or RuntimePlatform.Android;

		/// <summary>
		/// Asks, the first time, for leave to add videos to the photo library (never to read it), so the
		/// question does not wait for the end of the first recording. Android needs no leave.
		/// </summary>
		public static void RequestSaveAccess()
		{
#if UNITY_IOS && !UNITY_EDITOR
			AppleVideoEncoder.RequestSaveAccess(RecordingFolder);
#elif UNITY_ANDROID && !UNITY_EDITOR
			AndroidVideoEncoder.RetryPending();
#endif
		}

		public static bool SaveAccessPending =>
#if UNITY_IOS && !UNITY_EDITOR
			AppleVideoEncoder.SaveAccessPending;
#else
			false;
#endif

		/// <summary>Asks, the first time, for leave to record the microphone into videos.</summary>
		public static void RequestMicrophoneAccess() => MicrophoneTap.RequestAccess();
		public static bool MicrophoneAllowed => MicrophoneTap.IsAllowed;

		public bool IsRecording { get; private set; }
		public bool IsRecordingMicrophone => IsRecording && microphone != null;
		public bool IsSaving { get; private set; }
		public double RecordedSeconds => IsRecording ? clock.Elapsed.TotalSeconds : 0;
		public event Action Changed = delegate { };

		/// <summary>Whether the file reached the photo library, with a warning for a partial video or the reason saving failed.</summary>
		public event Action<bool, string> Finished = delegate { };

		private readonly Stopwatch clock = new();
		private IVideoEncoder encoder;
		private RenderTexture source;
		private TextureFormat readbackFormat = TextureFormat.RGBA32;
		private AudioListenerTap tap;
		private bool ownsTap;
		private MicrophoneTap microphone;
		private double microphoneStartSeconds;
		private long microphoneFramesWritten;
		private NativeArray<float> audioScratch;
		private double frameInterval, nextFrameAt;
		private long audioSamplesWritten;
		private int audioSampleRate, audioChannels;
		private int session, frameBytes;
		private int consecutiveReadbackErrors;
		private bool captureInterrupted;
		private bool finishRequested;
		private double saveStarted;
		private readonly Queue<(AsyncGPUReadbackRequest request, double seconds)> framesBeingRead = new(MaxFramesBeingRead);

		public bool Begin(RenderTexture texture, int framesPerSecond, AudioListener listener, bool withMicrophone)
		{
			if (IsRecording || IsSaving || texture == null || !isActiveAndEnabled) return false;

#if UNITY_IOS && !UNITY_EDITOR
			if (!AppleVideoEncoder.MaySave)
			{
				Finished.Invoke(false, "Allow Lasertag to add videos to Photos in Settings.");
				return false;
			}
#endif
			if (!IsSupported || !SystemInfo.supportsAsyncGPUReadback)
			{
				Finished.Invoke(false, "Video recording is not available on this device");
				return false;
			}

			// Starting the microphone can change how the device plays sound.
			bool gameAudio = listener != null && listener.isActiveAndEnabled;
			microphone = withMicrophone ? MicrophoneTap.TryStart() : null;
			audioSampleRate = gameAudio ? AudioSettings.outputSampleRate : 0;
			audioChannels = gameAudio ? ChannelCount(AudioSettings.speakerMode) : 0;
			string path = Path.Combine(RecordingFolder, $"lasertag-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.mp4");
			bool began;
			try
			{
				encoder = CreateEncoder(texture);
				began = encoder.Begin(path, texture.width, texture.height, framesPerSecond, audioSampleRate, audioChannels,
					microphone?.SampleRate ?? 0, microphone?.Channels ?? 0);
			}
			catch (Exception e)
			{
				return StartFailed(e.Message);
			}

			if (!began) return StartFailed(encoder.Error);
			if (microphone != null && !encoder.HasAudio(AudioTrack.Microphone)) StopMicrophone();
			source = texture;
			frameBytes = texture.width * texture.height * 4;
			frameInterval = 1.0 / framesPerSecond;
			nextFrameAt = 0;
			audioSamplesWritten = 0;
			microphoneFramesWritten = 0;
			consecutiveReadbackErrors = 0;
			captureInterrupted = false;
			finishRequested = false;
			session++;

			if (gameAudio && encoder.HasAudio(AudioTrack.Game))
			{
				ownsTap = !listener.TryGetComponent(out tap);
				if (ownsTap) tap = listener.gameObject.AddComponent<AudioListenerTap>();
				int size = audioSampleRate * audioChannels * AudioScratchSeconds;
				if (audioScratch.IsCreated && audioScratch.Length != size) audioScratch.Dispose();
				if (!audioScratch.IsCreated) audioScratch = new NativeArray<float>(size, Allocator.Persistent);
				tap.Prepare(audioSampleRate, audioChannels);
			}

			clock.Restart();
			IsRecording = true;
			CaptureFrames().RunUntilCancelled();
			Changed();
			return true;
		}

		private bool StartFailed(string error)
		{
			StopMicrophone();
			encoder?.Dispose();
			encoder = null;
			Finished.Invoke(false, error);
			return false;
		}

		public void End() => End(false);

		private void End(bool immediately)
		{
			if (!IsRecording)
			{
				if (immediately && IsSaving) FinishEncoding();
				return;
			}

			IsRecording = false;
			IsSaving = true;
			clock.Stop();
			saveStarted = Time.realtimeSinceStartupAsDouble;
			SubmitFrames();
			if (encoder.State == VideoEncoderState.Recording)
			{
				WriteHeardAudio();
				WriteMicrophone();
			}
			StopMicrophone();
			if (tap != null)
			{
				tap.StopCollecting();
				if (ownsTap) Destroy(tap);
			}
			tap = null;
			ownsTap = false;
			source = null;

			if (immediately || framesBeingRead.Count == 0) FinishEncoding();
			Changed();
		}

		private void FinishEncoding()
		{
			if (finishRequested) return;
			finishRequested = true;
			framesBeingRead.Clear();
			encoder.Finish();
		}

		private async Awaitable CaptureFrames()
		{
			int capturedSession = session;
			while (true)
			{
				await Awaitable.EndOfFrameAsync(destroyCancellationToken);
				if (!IsRecording || capturedSession != session) return;
				if (!source)
				{
					captureInterrupted = true;
					End();
					return;
				}

				SubmitFrames();
				if (captureInterrupted) return;
				double now = clock.Elapsed.TotalSeconds;
				if (now < nextFrameAt) continue;
				if (framesBeingRead.Count >= MaxFramesBeingRead || !encoder.CanAcceptVideo)
				{
					using ProfilerMarker.AutoScope skipped = BackloggedMarker.Auto();
					continue;
				}

				// A late frame doesn't pull the ones after it early.
				nextFrameAt = Math.Max(nextFrameAt + frameInterval, now - frameInterval / 2);
				using ProfilerMarker.AutoScope read = ReadbackMarker.Auto();
				try
				{
					framesBeingRead.Enqueue((AsyncGPUReadback.Request(source, 0, readbackFormat), now));
				}
				catch (Exception error)
				{
					InterruptCapture(error);
					return;
				}
			}
		}

		private void InterruptCapture(Exception error = null)
		{
			captureInterrupted = true;
			framesBeingRead.Clear();
			if (error != null) UnityEngine.Debug.LogException(error, this);
		}

		// Only the main thread owns the queue and the JNI buffers. Submit in capture order.
		private void SubmitFrames()
		{
			try
			{
				while (framesBeingRead.TryPeek(out (AsyncGPUReadbackRequest request, double seconds) frame))
				{
					if (!frame.request.done && !frame.request.hasError)
					{
						if (IsRecording && clock.Elapsed.TotalSeconds - frame.seconds >= ReadbackTimeoutSeconds)
							InterruptCapture();
						return;
					}

					framesBeingRead.Dequeue();
					if (frame.request.hasError || frame.request.layerDataSize != frameBytes)
					{
						if (++consecutiveReadbackErrors >= MaxConsecutiveReadbackErrors) InterruptCapture();
					}
					else
					{
						consecutiveReadbackErrors = 0;
						if (encoder.AppendVideo(frame.request.GetData<byte>(), frame.seconds)) continue;
					}
					using ProfilerMarker.AutoScope dropped = DroppedMarker.Auto();
				}
			}
			catch (Exception error)
			{
				InterruptCapture(error);
			}
		}

		private void Update()
		{
			if (IsRecording)
			{
				SubmitFrames();
				if (captureInterrupted || encoder.State != VideoEncoderState.Recording) End(true);
				else
				{
					WriteHeardAudio();
					WriteMicrophone();
				}
			}

			if (!IsSaving) return;
			double elapsed = Time.realtimeSinceStartupAsDouble - saveStarted;
			if (!finishRequested)
			{
				SubmitFrames();
				if (framesBeingRead.Count > 0 && elapsed < DrainSeconds) return;
				FinishEncoding();
			}

			VideoEncoderState state = encoder.State;
			bool pending = state is VideoEncoderState.Recording or VideoEncoderState.Finishing;
			if (pending && elapsed < SaveTimeoutSeconds) return;
			string error = pending ? "The device has not confirmed saving the video." : encoder.Error;
			if (captureInterrupted && state == VideoEncoderState.Saved) error = "Video capture stopped early.";
			encoder.Dispose();
			encoder = null;
			IsSaving = false;
			Changed();
			Finished.Invoke(state == VideoEncoderState.Saved, error);
		}

		private void WriteHeardAudio()
		{
			if (tap == null || !encoder.CanAcceptAudio(AudioTrack.Game)) return;
			int count = tap.Take(audioScratch);
			if (count == 0) return;
			encoder.AppendAudio(AudioTrack.Game, audioScratch, count, (double)audioSamplesWritten / audioSampleRate);
			audioSamplesWritten += count / audioChannels;
		}

		private void WriteMicrophone()
		{
			if (microphone == null) return;
			if (!encoder.CanAcceptAudio(AudioTrack.Microphone))
			{
				if (IsRecording && !encoder.HasAudio(AudioTrack.Microphone))
				{
					StopMicrophone();
					Changed();
				}
				return;
			}
			int count = microphone.Take();
			if (count == 0) return;

			int frames = count / microphone.Channels;
			// the microphone's own start lags the clock's; its first samples were heard just now
			if (microphoneFramesWritten == 0)
				microphoneStartSeconds = Math.Max(0, clock.Elapsed.TotalSeconds - (double)frames / microphone.SampleRate);
			encoder.AppendAudio(AudioTrack.Microphone, microphone.Samples, count,
				microphoneStartSeconds + (double)microphoneFramesWritten / microphone.SampleRate);
			microphoneFramesWritten += frames;
		}

		private void StopMicrophone()
		{
			microphone?.Stop();
			microphone = null;
		}

		// a recording left open when the app is put away would never be closed into a playable file
		private void OnApplicationPause(bool paused)
		{
			if (paused) End(true);
			else if (IsSaving) saveStarted = Time.realtimeSinceStartupAsDouble;
		}

		private void OnDisable() => End(true);

		private void OnDestroy()
		{
			if (audioScratch.IsCreated) audioScratch.Dispose();
			StopMicrophone();
			encoder?.Dispose();
			encoder = null;
		}

		private static int ChannelCount(AudioSpeakerMode mode) => mode switch
		{
			AudioSpeakerMode.Mono => 1,
			AudioSpeakerMode.Quad => 4,
			AudioSpeakerMode.Surround => 5,
			AudioSpeakerMode.Mode5point1 => 6,
			AudioSpeakerMode.Mode7point1 => 8,
			_ => 2,
		};

		private IVideoEncoder CreateEncoder(RenderTexture texture)
		{
#if UNITY_IOS && !UNITY_EDITOR
			// Metal can render directly in the pixel buffer's channel order.
			GraphicsFormat format = texture.graphicsFormat;
			bool bgra = (format is GraphicsFormat.B8G8R8A8_UNorm or GraphicsFormat.B8G8R8A8_SRGB) &&
			            SystemInfo.IsFormatSupported(format, GraphicsFormatUsage.ReadPixels);
			readbackFormat = bgra ? TextureFormat.BGRA32 : TextureFormat.RGBA32;
			return new AppleVideoEncoder(bgra);
#elif UNITY_ANDROID && !UNITY_EDITOR
			return new AndroidVideoEncoder();
#else
			return null;
#endif
		}
	}
}
