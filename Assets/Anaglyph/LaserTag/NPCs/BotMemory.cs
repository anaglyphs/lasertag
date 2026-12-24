using UnityEngine;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Short-lived squad history for route choices. No remembered position is a firing target.</summary>
	public sealed class BotMemory
	{
		private struct Loss
		{
			public Vector3 position, approach;
			public Vector3? cover, shooter;
			public float time;
		}

		private readonly Loss[] losses = new Loss[8];
		private readonly Vector3[] stops = new Vector3[16];
		private int lossCount, stopCount;
		private float lastCaution = -1;
		private int lastSide;
		public BotLearning Learning { get; } = new();

		public void Clear()
		{
			Learning.Clear();
			lossCount = stopCount = lastSide = 0;
			lastCaution = -1;
		}

		public float ChooseCaution()
		{
			lastCaution = lastCaution < 0 ? Random.value : Mathf.Repeat(lastCaution + Random.Range(0.3f, 0.7f), 1);
			float split = 0.5f - Learning.CautionAdvantage() * 0.32f;
			return lastCaution < split ? 0.5f * lastCaution / split :
				0.5f + 0.5f * (lastCaution - split) / (1 - split);
		}

		public int ChooseSide()
		{
			if (lastSide == 0) lastSide = Random.value < 0.5f ? 1 : -1;
			else if (Random.value < 0.75f) lastSide = -lastSide;
			return lastSide;
		}

		public void RememberStop(Vector3 point)
		{
			if (stopCount > 0 && (point - stops[(stopCount - 1) % stops.Length]).sqrMagnitude < 0.25f) return;
			stops[stopCount++ % stops.Length] = point;
		}

		public float Familiarity(Vector3 point)
		{
			float penalty = 0;
			for (int i = 0; i < Mathf.Min(stopCount, stops.Length); i++)
			{
				Vector3 stop = stops[(stopCount - 1 - i) % stops.Length];
				float proximity = 1 - (point - stop).sqrMagnitude / 2.25f;
				penalty = Mathf.Max(penalty, proximity * (1 - (float)i / stops.Length));
			}
			return penalty;
		}

		public void RememberLoss(Vector3 position, Vector3 approach, Vector3? cover, Vector3? shooter)
		{
			losses[lossCount++ % losses.Length] = new Loss
			{
				position = position, approach = approach, cover = cover, shooter = shooter, time = Time.time
			};
		}

		public float Risk(Vector3 point, out Vector3? shooter)
		{
			shooter = null;
			float risk = 0;
			for (int i = 0; i < Mathf.Min(lossCount, losses.Length); i++)
			{
				Loss loss = losses[(lossCount - 1 - i) % losses.Length];
				float age = (Time.time - loss.time) / 600;
				if (age >= 1) break;

				Vector3 leg = loss.position - loss.approach;
				float t = Mathf.Clamp01(Vector3.Dot(point - loss.approach, leg) / Mathf.Max(0.01f, leg.sqrMagnitude));
				Vector3 nearest = loss.approach + leg * t;
				float danger = 1 - (point - loss.position).sqrMagnitude / 4;
				danger = Mathf.Max(danger, 0.7f - (point - nearest).sqrMagnitude / 2);
				if (loss.cover.HasValue)
					danger = Mathf.Max(danger, 1 - (point - loss.cover.Value).sqrMagnitude / 2.25f);

				danger *= (1 - age) * (1 - (float)i / losses.Length);
				if (danger <= risk) continue;
				risk = danger;
				shooter = loss.shooter;
			}
			return risk;
		}
	}
}
