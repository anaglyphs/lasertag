#if UNITY_ANDROID
using System;
using Unity.Collections;
using UnityEngine;

namespace Anaglyph.Recording
{
	/// <summary>One MediaCodec and MediaMuxer recording, through VideoEncoder.java.</summary>
	internal sealed class AndroidVideoEncoder : IVideoEncoder
	{
		private const string EncoderClass = "com.anaglyph.recording.VideoEncoder";
		private const short MaxSample = short.MaxValue;
		private readonly AndroidJavaObject encoder;
		private readonly IntPtr getState, canAcceptVideo, hasAudio, appendVideo, appendAudio;
		private readonly jvalue[] trackArgument = new jvalue[1], videoArguments = new jvalue[2], audioArguments = new jvalue[4];
		private NativeArray<short> samples16;
		private string bridgeError;

		public static void RetryPending()
		{
			using AndroidJavaClass player = new("com.unity3d.player.UnityPlayer");
			using AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity");
			using AndroidJavaClass recorder = new(EncoderClass);
			recorder.CallStatic("retryPending", activity);
		}

		public AndroidVideoEncoder()
		{
			using AndroidJavaClass player = new("com.unity3d.player.UnityPlayer");
			using AndroidJavaObject activity = player.GetStatic<AndroidJavaObject>("currentActivity");
			encoder = new AndroidJavaObject(EncoderClass, activity);
			IntPtr type = encoder.GetRawClass();
			getState = AndroidJNIHelper.GetMethodID(type, "getState", "()I");
			canAcceptVideo = AndroidJNIHelper.GetMethodID(type, "canAcceptVideo", "()Z");
			hasAudio = AndroidJNIHelper.GetMethodID(type, "hasAudio", "(I)Z");
			appendVideo = AndroidJNIHelper.GetMethodID(type, "appendVideo", "(Ljava/nio/ByteBuffer;J)Z");
			appendAudio = AndroidJNIHelper.GetMethodID(type, "appendAudio", "(ILjava/nio/ByteBuffer;IJ)V");
		}

		public VideoEncoderState State => bridgeError != null ? VideoEncoderState.Failed :
			(VideoEncoderState)AndroidJNI.CallIntMethod(encoder.GetRawObject(), getState, Array.Empty<jvalue>());
		public string Error => bridgeError ?? encoder.Call<string>("getError");
		public bool CanAcceptVideo => AndroidJNI.CallBooleanMethod(encoder.GetRawObject(), canAcceptVideo, Array.Empty<jvalue>());

		public bool HasAudio(AudioTrack track)
		{
			trackArgument[0].i = (int)track;
			return AndroidJNI.CallBooleanMethod(encoder.GetRawObject(), hasAudio, trackArgument);
		}

		public bool CanAcceptAudio(AudioTrack track) => HasAudio(track);

		public bool Begin(string filePath, int width, int height, int framesPerSecond, int audioSampleRate, int audioChannels,
			int microphoneSampleRate, int microphoneChannels) =>
			encoder.Call<bool>("begin", filePath, width, height, framesPerSecond, audioSampleRate, audioChannels, microphoneSampleRate, microphoneChannels);

		public bool AppendVideo(NativeArray<byte> rgba, double seconds)
		{
			IntPtr buffer = AndroidJNI.NewDirectByteBuffer(rgba);
			try
			{
				if (buffer == IntPtr.Zero) return false;
				videoArguments[0].l = buffer;
				videoArguments[1].j = Micros(seconds);
				return AndroidJNI.CallBooleanMethod(encoder.GetRawObject(), appendVideo, videoArguments);
			}
			finally { ReleaseBuffer(buffer); }
		}

		public void AppendAudio(AudioTrack track, NativeArray<float> samples, int sampleCount, double seconds)
		{
			if (samples16.Length < sampleCount)
			{
				if (samples16.IsCreated) samples16.Dispose();
				samples16 = new NativeArray<short>(samples.Length, Allocator.Persistent);
			}

			for (int i = 0; i < sampleCount; i++)
				samples16[i] = (short)(Mathf.Clamp(samples[i], -1, 1) * MaxSample);

			IntPtr buffer = AndroidJNI.NewDirectByteBuffer(samples16.Reinterpret<byte>(sizeof(short)));
			try
			{
				if (buffer == IntPtr.Zero) return;
				audioArguments[0].i = (int)track;
				audioArguments[1].l = buffer;
				audioArguments[2].i = sampleCount * sizeof(short);
				audioArguments[3].j = Micros(seconds);
				AndroidJNI.CallVoidMethod(encoder.GetRawObject(), appendAudio, audioArguments);
			}
			finally { ReleaseBuffer(buffer); }
		}

		private void ReleaseBuffer(IntPtr buffer)
		{
			IntPtr exception = AndroidJNI.ExceptionOccurred();
			if (exception != IntPtr.Zero)
			{
				AndroidJNI.ExceptionClear();
				AndroidJNI.DeleteLocalRef(exception);
				bridgeError = "The device could not accept the recording data";
			}

			if (buffer != IntPtr.Zero) AndroidJNI.DeleteLocalRef(buffer);
			else bridgeError = "The device could not open the recording buffer";
		}

		public void Finish() => encoder.Call("finish");

		public void Dispose()
		{
			if (samples16.IsCreated) samples16.Dispose();
			encoder.Dispose();
		}

		private static long Micros(double seconds) => (long)(seconds * 1e6);
	}
}
#endif
