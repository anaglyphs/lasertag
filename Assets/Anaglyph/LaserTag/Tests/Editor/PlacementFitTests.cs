using System.Collections.Generic;
using Anaglyph.LaserTag.Placement;
using NUnit.Framework;
using UnityEngine;

namespace Anaglyph.LaserTag.Tests
{
	public class PlacementFitTests
	{
		private readonly List<GameObject> created = new();

		private static PlacementRules TurretRules => new()
		{
			surfaces = PlacementSurface.Floor,
			size = new Vector3(0.6f, 0.8f, 0.6f),
			clearance = 0.1f,
			requiredSupport = 0.85f,
			flatnessTolerance = 0.05f,
			maxTiltDegrees = 15,
			supportLayers = Physics.DefaultRaycastLayers,
			blockingLayers = Physics.DefaultRaycastLayers
		};

		[SetUp]
		public void BuildRoom()
		{
			Box(new Vector3(0, -0.05f, 0), new Vector3(10, 0.1f, 10)); // floor, top at 0
			Box(new Vector3(0, 1.5f, 3.05f), new Vector3(10, 3, 0.1f)); // wall facing -z, at z = 3
		}

		[TearDown]
		public void Clear()
		{
			foreach (GameObject go in created) Object.DestroyImmediate(go);
			created.Clear();
		}

		private void Box(Vector3 center, Vector3 size)
		{
			GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube);
			box.transform.position = center;
			box.transform.localScale = size;
			created.Add(box);
			Physics.SyncTransforms();
		}

		private static PlacementVerdict Aim(Vector3 from, Vector3 to, PlacementRules rules, out Pose pose)
		{
			Assert.IsTrue(Physics.Raycast(from, to - from, out RaycastHit hit), "aim ray missed");
			return PlacementFit.Evaluate(hit, 0, rules, out pose);
		}

		[Test]
		public void OpenFloorFits()
		{
			PlacementVerdict verdict = Aim(new Vector3(0, 2, -2), new Vector3(0, 0, 0), TurretRules, out Pose pose);
			Assert.AreEqual(PlacementVerdict.Fits, verdict);
			Assert.AreEqual(0, pose.position.y, 0.01f);
		}

		[Test]
		public void PoleTopIsUnsupported()
		{
			Box(new Vector3(-2, 0.5f, 0), new Vector3(0.08f, 1, 0.08f));
			Assert.AreEqual(PlacementVerdict.Unsupported,
				Aim(new Vector3(-2, 3, 0), new Vector3(-2, 0, 0), TurretRules, out _));
		}

		[Test]
		public void NarrowLedgeIsUnsupported()
		{
			Box(new Vector3(2, 0.5f, 0), new Vector3(0.3f, 1, 2)); // half as wide as the turret
			Assert.AreEqual(PlacementVerdict.Unsupported,
				Aim(new Vector3(2, 3, 0), new Vector3(2, 0, 0), TurretRules, out _));
		}

		[Test]
		public void WideTableTopFits()
		{
			Box(new Vector3(2, 0.5f, 0), new Vector3(1, 1, 1));
			PlacementVerdict verdict = Aim(new Vector3(2, 3, 0), new Vector3(2, 0, 0), TurretRules, out Pose pose);
			Assert.AreEqual(PlacementVerdict.Fits, verdict);
			Assert.AreEqual(1, pose.position.y, 0.01f);
		}

		[Test]
		public void UnderLowShelfIsObstructed()
		{
			Box(new Vector3(0, 0.6f, -1), new Vector3(0.1f, 0.05f, 0.1f));
			Assert.AreEqual(PlacementVerdict.Obstructed,
				Aim(new Vector3(0, 2, -2.5f), new Vector3(0, 0, -1.2f), TurretRules, out _));
		}

		[Test]
		public void AgainstWallIsObstructed()
		{
			Assert.AreEqual(PlacementVerdict.Obstructed,
				Aim(new Vector3(0, 2, 0), new Vector3(0, 0, 2.8f), TurretRules, out _));
		}

		[Test]
		public void FloorObjectRefusesWall()
		{
			Assert.AreEqual(PlacementVerdict.WrongSurface,
				Aim(new Vector3(0, 1.5f, 0), new Vector3(0, 1.5f, 3), TurretRules, out _));
		}

		[Test]
		public void WallObjectFacesOutOfWall()
		{
			PlacementRules shield = TurretRules;
			shield.surfaces = PlacementSurface.Wall;
			shield.size = new Vector3(0.5f, 0.5f, 0.1f);

			PlacementVerdict verdict = Aim(new Vector3(0, 1.5f, 0), new Vector3(0, 1.5f, 3), shield, out Pose pose);
			Assert.AreEqual(PlacementVerdict.Fits, verdict);
			Assert.Greater(Vector3.Dot(pose.forward, Vector3.back), 0.99f);
		}

		[Test]
		public void WallObjectRefusesFloor()
		{
			PlacementRules shield = TurretRules;
			shield.surfaces = PlacementSurface.Wall;
			Assert.AreEqual(PlacementVerdict.WrongSurface,
				Aim(new Vector3(0, 2, -2), Vector3.zero, shield, out _));
		}
	}
}
