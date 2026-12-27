using UnityEngine;
using UnityEngine.AI;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Estimates movement from confirmed sightings and searches plausible continuations on the scan.</summary>
	public sealed class BotPrediction
	{
		public const float MemorySeconds = 5;

		private readonly BotCover cover;
		private readonly float bulletSpeed;
		private Vector3 velocity;
		private Vector3? previousGuess;
		private Vector3 steadyHead;

		public float SteadySeconds { get; private set; }
		public float LastSeen { get; private set; }
		public Vector3 Head { get; private set; }
		public float Age => Time.time - LastSeen;

		public BotPrediction(BotCover cover, float bulletSpeed)
		{
			this.cover = cover;
			this.bulletSpeed = bulletSpeed;
		}

		public void Observe(Vector3 head, bool continuous)
		{
			float elapsed = Age;
			Vector3 step = head - Head;
			bool tracking = continuous && elapsed > 0 && elapsed <= 0.5f;
			// Allow small headset movements, but measure from one point so a slow walk breaks the hold.
			if (!tracking || (head - steadyHead).sqrMagnitude > 0.09f * 0.09f)
			{
				steadyHead = head;
				SteadySeconds = 0;
			}
			else SteadySeconds += elapsed;

			step.y = 0;
			// Crouching, tracking corrections and time spent hidden aren't evidence of a sprint.
			if (!tracking || step.magnitude > 6 * elapsed)
				velocity = Vector3.zero;
			else
			{
				Vector3 measured = step / elapsed;
				if (Vector3.Dot(measured, velocity) < 0) velocity = Vector3.zero;
				velocity = Vector3.Lerp(velocity, measured, 1 - Mathf.Exp(-elapsed / 0.16f));
				if (velocity.sqrMagnitude < 0.09f) velocity = Vector3.zero;
			}

			Head = head;
			LastSeen = Time.time;
			previousGuess = null;
		}

		public void Remember(Vector3 head, float time)
		{
			SteadySeconds = 0;
			Head = head;
			LastSeen = time;
			velocity = Vector3.zero;
			previousGuess = null;
		}

		public Vector3 LeadShot(Vector3 muzzle)
		{
			if (velocity == Vector3.zero || bulletSpeed <= 0) return Head;
			float flight = Mathf.Min(0.3f, Vector3.Distance(muzzle, Head) / bulletSpeed);
			Vector3 lead = Head + velocity * flight;
			return cover.Clear(Head, lead) ? lead : Head;
		}

		public Vector3 ForecastHead()
		{
			if (velocity == Vector3.zero || !BotCover.TryFloorBelow(Head, out Vector3 floor)) return Head;
			Vector3 offset = Vector3.ClampMagnitude(velocity * 0.7f, 2);
			return TryStep(floor, offset, Head.y - floor.y, out Vector3 ahead) ? Head + (ahead - floor) : Head;
		}

		private bool TryStep(Vector3 start, Vector3 step, float eyeHeight, out Vector3 end)
		{
			Vector3 point = start + step;
			bool sampled = cover.TrySample(start, point, 0.35f, out NavMeshHit sample);
			if (sampled) point = sample.position;
			if (NavMesh.Raycast(start, point, out NavMeshHit edge, NavMesh.AllAreas))
			{
				if (!float.IsFinite(edge.distance) ||
				    !cover.TrySample(start, Vector3.MoveTowards(edge.position, start, 0.3f), 0.35f, out sample) ||
				    NavMesh.Raycast(start, sample.position, out _, NavMesh.AllAreas))
				{
					end = start;
					return false;
				}
				sampled = true;
			}

			end = sample.position;
			return sampled && (end - start).sqrMagnitude > 0.04f && cover.CanTraverse(start, end, eyeHeight + 0.16f);
		}

		public bool TrySearchPoint(Vector3 eye, Vector3 flank, float returnBias, Vector3 push,
			out Vector3 best, out Vector3 aim)
		{
			best = default;
			aim = Head;
			if (!BotCover.TryFloorBelow(Head, out Vector3 floor)) return false;
			float eyeHeight = Head.y - floor.y;

			Vector3 forward = velocity.sqrMagnitude > 0.25f
				? velocity.normalized
				: Vector3.ProjectOnPlane(Head - eye, Vector3.up).normalized;
			float distance = Mathf.Clamp((Age + 0.5f) * Mathf.Max(1.25f, velocity.magnitude), 1, 4.5f);
			float confidence = Mathf.Clamp01(velocity.magnitude / 1.5f) * Mathf.Clamp01(1 - Age / MemorySeconds);
			float bestScore = float.NegativeInfinity;

			// Follow the observed heading to the first obstruction, then consider both turns.
			if (!TryStep(floor, forward * distance, eyeHeight, out Vector3 straight)) straight = floor;
			Vector3 bend = Vector3.MoveTowards(floor, straight, distance * 0.45f);
			bend = cover.TrySample(floor, bend, 0.35f, out NavMeshHit turn) &&
			       !NavMesh.Raycast(floor, turn.position, out _, NavMesh.AllAreas) ? turn.position : floor;
			float remaining = Mathf.Max(0, distance - Vector3.Distance(floor, bend));
			Vector3 right = Vector3.Cross(Vector3.up, forward);
			Vector3 choice = floor;
			if (returnBias > 0) Consider(floor);
			if (push.sqrMagnitude > 0.04f && TryStep(floor, push.normalized * distance, eyeHeight, out Vector3 closing))
				Consider(closing);
			Consider(straight);
			if (flank != Vector3.zero && TryStep(floor, flank * 3, eyeHeight, out Vector3 wide)) Consider(wide);
			for (int sign = -1; sign <= 1; sign += 2)
			{
				Vector3 side = right * sign;
				if (TryStep(bend, side * remaining, eyeHeight, out Vector3 corner)) Consider(corner);
				if (TryStep(floor, (forward + side).normalized * distance, eyeHeight, out Vector3 diagonal)) Consider(diagonal);
			}

			if (float.IsNegativeInfinity(bestScore) && !BotCover.FitsAt(floor, eyeHeight + 0.16f)) return false;
			best = choice;
			aim = choice + Vector3.up * eyeHeight;
			previousGuess = choice;
			return true;

			void Consider(Vector3 point)
			{
				if (!BotCover.FitsAt(point, eyeHeight + 0.16f)) return;
				bool headVisible = cover.Clear(eye, point + Vector3.up * eyeHeight);
				bool torsoVisible = cover.Clear(eye, point + Vector3.up * (eyeHeight * 0.65f));
				if (headVisible && torsoVisible) return;

				float score = Vector3.Dot(forward, (point - floor).normalized) * confidence * 3;
				score += Vector3.Dot(point - floor, flank);
				score += Vector3.Dot(push, (point - floor).normalized) * 5;
				score -= returnBias * Mathf.Min(3, Vector3.Distance(point, floor)) * 2;
				if (!headVisible) score += 2;
				if (!torsoVisible) score += 1;
				if (previousGuess.HasValue && Vector3.Distance(point, previousGuess.Value) < 1.5f) score -= 4;
				if (score <= bestScore) return;
				bestScore = score;
				choice = point;
			}
		}
	}
}
