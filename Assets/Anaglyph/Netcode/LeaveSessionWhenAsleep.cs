using System;
using System.Threading;
using UnityEngine;

namespace Anaglyph.Netcode
{
	/// <summary>
	/// Ends the session once the device has slept too long. The game loop is frozen while asleep, so a
	/// background thread lets go of the Wi-Fi Direct group on time and the rest of the session is ended on wake.
	/// Peers already drop a silent device after their transport's disconnect timeout.
	/// </summary>
	public sealed class LeaveSessionWhenAsleep : MonoBehaviour
	{
		[SerializeField, Min(0)] private float secondsAsleepBeforeLeaving = 60;

		private readonly object sleepLock = new();
		private ManualResetEventSlim woke;
		// wall clock, because monotonic clocks stop while the device is suspended
		private DateTime fellAsleepAt;

		private void OnApplicationPause(bool paused)
		{
			if (paused) FallAsleep();
			else Wake();
		}

		private void OnDestroy() => SignalWoke();

		private void FallAsleep()
		{
			if (woke != null || NetcodeManagement.State == NetcodeState.Disconnected) return;

			fellAsleepAt = DateTime.UtcNow;
			ManualResetEventSlim wokeSignal = woke = new ManualResetEventSlim();
			TimeSpan timeout = TimeSpan.FromSeconds(secondsAsleepBeforeLeaving);
			new Thread(() => LeaveDirectGroupUnlessWoken(wokeSignal, timeout))
				{ IsBackground = true, Name = nameof(LeaveSessionWhenAsleep) }.Start();
		}

		private void Wake()
		{
			if (woke == null) return;
			SignalWoke();

			bool sleptTooLong = (DateTime.UtcNow - fellAsleepAt).TotalSeconds >= secondsAsleepBeforeLeaving;
			if (sleptTooLong && NetcodeManagement.State != NetcodeState.Disconnected)
			{
				Debug.Log($"[{nameof(LeaveSessionWhenAsleep)}] asleep over {secondsAsleepBeforeLeaving} s, leaving the session");
				NetcodeManagement.Disconnect();
			}
		}

		private void SignalWoke()
		{
			if (woke == null) return;
			lock (sleepLock) woke.Set();
			woke = null;
		}

		private void LeaveDirectGroupUnlessWoken(ManualResetEventSlim wokeSignal, TimeSpan timeout)
		{
			// sleep can stall this wait past the timeout; waking always ends it
			if (wokeSignal.Wait(timeout)) return;

#if UNITY_ANDROID && !UNITY_EDITOR
			AndroidJNI.AttachCurrentThread();
#endif
			try
			{
				lock (sleepLock)
					if (!wokeSignal.IsSet)
						NetcodeManagement.LeaveDirectGroupWhilePaused();
			}
			finally
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				AndroidJNI.DetachCurrentThread();
#endif
			}
		}
	}
}
