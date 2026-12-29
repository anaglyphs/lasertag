#if UNITY_IOS
using System;
using System.Runtime.InteropServices;
using Unity.Collections;

namespace Anaglyph.Recording
{
	/// <summary>One AVAssetWriter recording, through AnaglyphVideoEncoder.mm.</summary>
	internal sealed class AppleVideoEncoder : IVideoEncoder
	{
		[DllImport("__Internal")] private static extern IntPtr AnaglyphVideoEncoderCreate();
		[DllImport("__Internal")] private static extern void AnaglyphVideoEncoderRelease(IntPtr handle);
		[DllImport("__Internal")] [return: MarshalAs(UnmanagedType.I1)]
		private static extern bool AnaglyphVideoEncoderBegin(IntPtr handle, string path, int width, int height, int framesPerSecond, int sampleRate, int channels, int microphoneSampleRate, int microphoneChannels);
		[DllImport("__Internal")] [return: MarshalAs(UnmanagedType.I1)]
		private static extern bool AnaglyphVideoEncoderCanAcceptVideo(IntPtr handle);
		[DllImport("__Internal")] [return: MarshalAs(UnmanagedType.I1)]
		private static extern bool AnaglyphVideoEncoderHasAudio(IntPtr handle, int track);
		[DllImport("__Internal")] [return: MarshalAs(UnmanagedType.I1)]
		private static extern bool AnaglyphVideoEncoderCanAcceptAudio(IntPtr handle, int track);
		[DllImport("__Internal")] [return: MarshalAs(UnmanagedType.I1)]
		private static extern bool AnaglyphVideoEncoderAppendVideo(IntPtr handle, ref byte pixelsBottomRowFirst, double seconds, int bgra);
		[DllImport("__Internal")] private static extern void AnaglyphVideoEncoderAppendAudio(IntPtr handle, int track, ref float interleaved, int frameCount, double seconds);
		[DllImport("__Internal")] private static extern void AnaglyphVideoEncoderFinish(IntPtr handle);
		[DllImport("__Internal")] private static extern int AnaglyphVideoEncoderState(IntPtr handle);
		[DllImport("__Internal")] private static extern IntPtr AnaglyphVideoEncoderError(IntPtr handle);
		[DllImport("__Internal")] private static extern int AnaglyphVideoEncoderSaveAccess();
		[DllImport("__Internal")] private static extern void AnaglyphVideoEncoderRequestSaveAccess(string folder);

		private readonly int[] channelsByTrack = new int[3];
		private readonly bool bgra;
		private IntPtr handle = AnaglyphVideoEncoderCreate();

		public AppleVideoEncoder(bool bgra) => this.bgra = bgra;

		public static void RequestSaveAccess(string folder) => AnaglyphVideoEncoderRequestSaveAccess(folder);
		public static bool SaveAccessPending => AnaglyphVideoEncoderSaveAccess() == 0;
		public static bool MaySave => AnaglyphVideoEncoderSaveAccess() == 1;

		public VideoEncoderState State => (VideoEncoderState)AnaglyphVideoEncoderState(handle);
		public string Error => Marshal.PtrToStringUTF8(AnaglyphVideoEncoderError(handle));
		public bool CanAcceptVideo => AnaglyphVideoEncoderCanAcceptVideo(handle);
		public bool HasAudio(AudioTrack track) => AnaglyphVideoEncoderHasAudio(handle, (int)track);
		public bool CanAcceptAudio(AudioTrack track) => AnaglyphVideoEncoderCanAcceptAudio(handle, (int)track);

		public bool Begin(string filePath, int width, int height, int framesPerSecond, int audioSampleRate, int audioChannels,
			int microphoneSampleRate, int microphoneChannels)
		{
			channelsByTrack[(int)AudioTrack.Game] = audioChannels;
			channelsByTrack[(int)AudioTrack.Microphone] = microphoneChannels;
			return AnaglyphVideoEncoderBegin(handle, filePath, width, height, framesPerSecond, audioSampleRate, audioChannels, microphoneSampleRate, microphoneChannels);
		}

		public bool AppendVideo(NativeArray<byte> pixels, double seconds) =>
			AnaglyphVideoEncoderAppendVideo(handle, ref MemoryMarshal.GetReference(pixels.AsReadOnlySpan()), seconds, bgra ? 1 : 0);

		public void AppendAudio(AudioTrack track, NativeArray<float> samples, int sampleCount, double seconds) =>
			AnaglyphVideoEncoderAppendAudio(handle, (int)track, ref MemoryMarshal.GetReference(samples.AsReadOnlySpan()), sampleCount / channelsByTrack[(int)track], seconds);

		public void Finish() => AnaglyphVideoEncoderFinish(handle);

		public void Dispose()
		{
			if (handle == IntPtr.Zero) return;
			AnaglyphVideoEncoderRelease(handle);
			handle = IntPtr.Zero;
		}
	}
}
#endif
