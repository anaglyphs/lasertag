using Anaglyph.XR.SharedSpaces;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Anaglyph.LaserTag.Tests
{
	public class KeyframeGraphSolveJobTests
	{
		[Test]
		public void YawAcrossPiBranchCutSolvesWithoutFullTurnWindup()
		{
			var knots = new NativeArray<KeyframeGraphKnot>(2, Allocator.TempJob);
			var edges = new NativeArray<KeyframeEdge>(1, Allocator.TempJob);
			var weights = new NativeArray<KeyframeEdgeWeight>(1, Allocator.TempJob);
			var state = new NativeArray<double4>(2, Allocator.TempJob);
			var largestStep = new NativeArray<double>(1, Allocator.TempJob);

			try
			{
				knots[0] = new KeyframeGraphKnot { origin = float3.zero, path = 0f, previous = -1, next = 1, isFixed = true };
				knots[1] = new KeyframeGraphKnot { origin = new float3(0f, 0f, 2f), path = 2f, previous = 0, next = -1, isFixed = false };

				// Knot 0 is fixed near +pi (+3.05 rad). Knot 1 starts across the branch cut near -pi (-3.05 rad),
				// only ~0.183 rad away in shortest-arc yaw. A loop edge also constrains yawA + 0.25 == yawB
				// (expected wrapped yawB = 3.05 + 0.25 - 2*pi = -2.9831853 rad).
				const double startA = 3.05;
				const double startB = -3.05;
				const float edgeYaw = 0.25f;
				double expectedYawB = startA + edgeYaw - 2.0 * math.PI;

				edges[0] = new KeyframeEdge
				{
					knotA = 0,
					knotB = 1,
					pointA = float3.zero,
					pointB = float3.zero,
					yaw = edgeYaw,
				};

				weights[0] = new KeyframeEdgeWeight
				{
					sight = new float3(0f, 0f, 1f),
					along = 100f,
					across = 100f,
					height = 100f,
					yaw = 10000f,
				};

				state[0] = new double4(0, 0, 0, startA);
				state[1] = new double4(0, 0, 0, startB);

				var job = new KeyframeGraphSolveJob
				{
					knots = knots,
					edges = edges,
					weights = weights,
					state = state,
					largestStep = largestStep,
					positionRateSquared = 1e-3,
					yawRateSquared = 1e-2,
					positionFloorSquared = 1e-4,
					yawFloorSquared = 1e-4,
					huber = 0.0,
				};

				job.Run();

				// Without branch-cut wrapping, largestStep would jump ~6.3 rad instead of < 0.2 rad.
				Assert.That(largestStep[0], Is.LessThan(0.25), "Solver took a multi-radian 2*pi wind-up step across +/-pi.");
				Assert.That(state[1].w, Is.GreaterThanOrEqualTo(-math.PI).And.LessThanOrEqualTo(math.PI));
				Assert.That(state[1].w, Is.EqualTo(expectedYawB).Within(0.02));
			}
			finally
			{
				knots.Dispose();
				edges.Dispose();
				weights.Dispose();
				state.Dispose();
				largestStep.Dispose();
			}
		}
	}
}
