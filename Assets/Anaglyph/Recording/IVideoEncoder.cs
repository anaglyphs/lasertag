using System;
using Unity.Collections;

namespace Anaglyph.Recording
{
	public enum VideoEncoderState { Idle, Recording, Finishing, Saved, Failed }

	/// <summary>Separate audio tracks in the file. Values match the stream numbers in the native encoders.</summary>
	internal enum AudioTrack { Game = 1, Microphone = 2 }

	/// <summary>A platform's video file writer: H.264/HEVC video and AAC audio tracks into one file, saved to the device's photo library.</summary>
	internal interface IVideoEncoder : IDisposable
	{
		VideoEncoderState State { get; }
		string Error { get; }
		bool CanAcceptVideo { get; }
		bool HasAudio(AudioTrack track);
		bool CanAcceptAudio(AudioTrack track);

		/// <summary>A sample rate of zero leaves out that audio track.</summary>
		bool Begin(string filePath, int width, int height, int framesPerSecond, int audioSampleRate, int audioChannels,
			int microphoneSampleRate, int microphoneChannels);

		/// <summary>One frame of four-byte pixels, bottom row first, drawn at <paramref name="seconds"/> after Begin.</summary>
		bool AppendVideo(NativeArray<byte> pixels, double seconds);

		/// <summary>Interleaved float samples whose first sample plays at <paramref name="seconds"/> after Begin.</summary>
		void AppendAudio(AudioTrack track, NativeArray<float> samples, int sampleCount, double seconds);

		void Finish();
	}
}
