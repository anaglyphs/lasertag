using System;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace Anaglyph
{
	/// <summary>A thread-local Perfetto slice. Use Latency for work that spans awaits.</summary>
	public readonly struct AndroidTrace : IDisposable
	{
#if UNITY_ANDROID && !UNITY_EDITOR
		private const string Library = "libandroid.so";
		private readonly bool active;

		[DllImport(Library)] private static extern byte ATrace_isEnabled();
		[DllImport(Library)] private static extern void ATrace_beginSection(string name);
		[DllImport(Library)] private static extern void ATrace_beginSection(ref byte name);
		[DllImport(Library)] private static extern void ATrace_endSection();
		[DllImport(Library)] private static extern void ATrace_setCounter(string name, long value);
		[DllImport(Library)] private static extern void ATrace_beginAsyncSection(string name, int cookie);
		[DllImport(Library)] private static extern void ATrace_endAsyncSection(string name, int cookie);
#endif

		public AndroidTrace(string name)
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			active = ATrace_isEnabled() != 0;
			if (active) ATrace_beginSection(name);
#endif
		}

		// Burst passes the first byte of a null-terminated FixedString without managed marshalling.
		public AndroidTrace(ref byte name)
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			active = ATrace_isEnabled() != 0;
			if (active) ATrace_beginSection(ref name);
#endif
		}

		public void Counter(string name, long value)
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (active) ATrace_setCounter(name, value);
#endif
		}

		public void Dispose()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (active) ATrace_endSection();
#endif
		}

		/// <summary>Elapsed time including queueing and waiting, independent of the executing thread.</summary>
		public readonly struct Latency : IDisposable
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			private static int nextCookie;
			private readonly string name;
			private readonly int cookie;

			[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
			private static void Reset() => nextCookie = 0;
#endif

			public Latency(string name)
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				this = default;
				if (ATrace_isEnabled() == 0) return;
				this.name = name;
				cookie = Interlocked.Increment(ref nextCookie);
				ATrace_beginAsyncSection(name, cookie);
#endif
			}

			public void Dispose()
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				if (name != null) ATrace_endAsyncSection(name, cookie);
#endif
			}
		}
	}
}
