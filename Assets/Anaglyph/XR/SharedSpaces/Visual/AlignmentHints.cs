using System.Collections.Generic;

namespace Anaglyph.XR.SharedSpaces
{
	/// <summary>What the player can do to help a headset that is still looking for where it is.</summary>
	public enum AlignmentHint
	{
		None,
		/// <summary>Waiting for the views to match against; nothing to do but wait.</summary>
		DownloadingMap,
		/// <summary>Frames came out too blurred to use.</summary>
		LookSlower,
		/// <summary>Frames show too little to match: blank walls, floor, sky.</summary>
		LookAtDetail,
		/// <summary>Clear frames that match nothing other headsets have seen.</summary>
		LookWhereOthersHave,
		/// <summary>Clear frames that match nothing of the map being relocalized against.</summary>
		LookWherePlayedBefore,
		/// <summary>Views found the map and the result is being made sure of.</summary>
		HoldSteady,
	}

	/// <summary>
	/// The hint most of the recent frames call for, so one odd frame doesn't change it. Frames
	/// that found the map win outright: the player is looking at the right place.
	/// </summary>
	public sealed class AlignmentHints
	{
		private const float WindowSeconds = 3f;

		private readonly Queue<(float time, AlignmentHint hint)> recent = new();
		private readonly int[] counts = new int[System.Enum.GetValues(typeof(AlignmentHint)).Length];
		private AlignmentHint shown;

		public void Observe(AlignmentHint hint, float time)
		{
			recent.Enqueue((time, hint));
			counts[(int)hint]++;
			Prune(time);
			shown = MostCalledFor(hint);
		}

		/// <summary>The hint as of the last frame; kept while no frame comes, since a slow one says nothing new.</summary>
		public AlignmentHint Current => shown;

		public void Clear()
		{
			recent.Clear();
			System.Array.Clear(counts, 0, counts.Length);
			shown = AlignmentHint.None;
		}

		private void Prune(float time)
		{
			while (recent.Count > 0 && time - recent.Peek().time > WindowSeconds)
				counts[(int)recent.Dequeue().hint]--;
		}

		private AlignmentHint MostCalledFor(AlignmentHint newest)
		{
			if (counts[(int)AlignmentHint.HoldSteady] > 0) return AlignmentHint.HoldSteady;
			AlignmentHint most = newest;
			for (int i = 0; i < counts.Length; i++)
				if (counts[i] > counts[(int)most]) most = (AlignmentHint)i;
			return most;
		}
	}
}
