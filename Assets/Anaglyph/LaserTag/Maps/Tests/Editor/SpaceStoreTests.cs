using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Anaglyph.LaserTag.Maps;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Space = Anaglyph.LaserTag.Maps.Space;

namespace Anaglyph.LaserTag.Tests
{
	public class SpaceStoreTests
	{
		private string root;
		private SpaceStore store;

		[SetUp]
		public void SetUp()
		{
			root = Path.Combine(Path.GetTempPath(), "lasertag-spaces-" + Guid.NewGuid().ToString("N"));
			store = new SpaceStore(Path.Combine(root, SpaceStore.CatalogFolder));
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(root)) Directory.Delete(root, true);
		}

		private static Space Sample()
		{
			Space space = Space.Create("Living room");
			Map map = Map.Create("Arena");
			map.objects.Add(new MapObjectRecord { prefabId = "Base", pose = new Pose(new Vector3(2, 0, 2), Quaternion.Euler(0, 180, 0)) });
			map.objects.Add(new MapObjectRecord { prefabId = "Flag", pose = new Pose(new Vector3(-2, 0, 2), Quaternion.identity) });
			space.maps.Add(map);
			space.maps.Add(Map.Create("Empty"));
			return space;
		}

		[Test]
		public void SpacesRoundTripThroughTheStore()
		{
			Space first = Sample();
			Space second = Sample();
			second.lastUsed = first.lastUsed + 10;
			Assert.That(store.Save(first), Is.True);
			Assert.That(store.Save(second), Is.True);
			Assert.That(File.Exists(store.SpacePath(first.id) + ".tmp"), Is.False, "the temp file is replaced, not left behind");

			List<Space> loaded = new SpaceStore(store.Directory).LoadAll();
			Assert.That(loaded.Count, Is.EqualTo(2));
			Assert.That(loaded[0].id, Is.EqualTo(second.id), "most recently used first");
			Assert.That(loaded[1].maps.Count, Is.EqualTo(1), "a map with no objects is not kept");
			first.maps.RemoveAt(1);
			Assert.That(JsonUtility.ToJson(loaded[1]), Is.EqualTo(JsonUtility.ToJson(first)));
			Assert.That(loaded[1].maps[0].objects.Count, Is.EqualTo(2));

			first.name = "Renamed";
			Assert.That(store.Save(first), Is.True);
			Assert.That(new SpaceStore(store.Directory).LoadAll().Find(s => s.id == first.id).name, Is.EqualTo("Renamed"));

			Assert.That(store.Delete(first.id), Is.True);
			Assert.That(new SpaceStore(store.Directory).LoadAll().Count, Is.EqualTo(1));
		}

		[Test]
		public void ASpaceWithoutObjectsIsNotKept()
		{
			Space space = Sample();
			Assert.That(store.Save(space), Is.True);
			File.WriteAllText(store.VisualMapPath(space.id), "map");
			string tagAnchorsOfAnOlderVersion = Path.Combine(store.Directory, space.id + ".private.json");
			File.WriteAllText(tagAnchorsOfAnOlderVersion, "{}");
			Assert.That(store.LoadAll().Count, Is.EqualTo(1), "a tag anchor file is not a space");

			space.maps[0].objects.Clear();
			Assert.That(store.Save(space), Is.True);
			Assert.That(File.Exists(store.SpacePath(space.id)), Is.False);
			Assert.That(store.HasVisualMap(space.id), Is.False);
			Assert.That(File.Exists(tagAnchorsOfAnOlderVersion), Is.False);

			File.WriteAllText(store.SpacePath(space.id), JsonUtility.ToJson(space));
			Assert.That(store.LoadAll(), Is.Empty, "a file of a space that is not kept is not listed");

			store.KeepsEverySpace = true;
			Assert.That(store.LoadAll().Count, Is.EqualTo(1));
			Assert.That(store.Save(space), Is.True);
			Assert.That(File.Exists(store.SpacePath(space.id)), Is.True);
		}

		[Test]
		public void BadEntriesAreDroppedWithoutRejectingTheSpace()
		{
			Space space = Sample();
			MapObjectRecord badObject = space.maps[0].objects[1]; badObject.pose.rotation = new Quaternion(0, 0, 0, 3f); space.maps[0].objects[1] = badObject;
			Directory.CreateDirectory(store.Directory);
			File.WriteAllText(store.SpacePath(space.id), JsonUtility.ToJson(space, true));

			LogAssert.Expect(LogType.Warning, new Regex("dropped object"));
			List<Space> loaded = store.LoadAll();
			Assert.That(loaded.Count, Is.EqualTo(1));
			Space result = loaded[0];
			Assert.That(result.maps.Count, Is.EqualTo(1), "the map with no objects is not loaded");
			Assert.That(result.maps[0].objects.Count, Is.EqualTo(1));
			Assert.That(result.maps[0].objects[0].prefabId, Is.EqualTo("Base"));
		}

		[Test]
		public void ASpaceSavedWithTagsAndAnchorsStillLoads()
		{
			Space space = Sample();
			string json = JsonUtility.ToJson(space, true);
			string withOldFields = json.Substring(0, json.LastIndexOf('}')) +
				",\"alignment\":{\"method\":1,\"tagSizeCm\":12.5,\"firstTagId\":2,\"secondTagId\":5}," +
				"\"tags\":[{\"id\":2,\"pose\":{\"position\":{\"x\":1,\"y\":1,\"z\":1},\"rotation\":{\"x\":0,\"y\":0,\"z\":0,\"w\":1}}}]," +
				"\"anchors\":[]}";
			Directory.CreateDirectory(store.Directory);
			File.WriteAllText(store.SpacePath(space.id), withOldFields);

			List<Space> loaded = store.LoadAll();
			Assert.That(loaded.Count, Is.EqualTo(1));
			Assert.That(loaded[0].maps[0].objects.Count, Is.EqualTo(2));
		}

		[Test]
		public void OneUnreadableFileDoesNotBlockTheRest()
		{
			Space good = Sample();
			Assert.That(store.Save(good), Is.True);
			File.WriteAllText(store.SpacePath(Space.NewId()), "{ this is not json");
			File.WriteAllText(store.SpacePath(Space.NewId()), JsonUtility.ToJson(Sample()));
			File.WriteAllText(Path.Combine(store.Directory, "notes.json"), "{}");
			File.WriteAllText(store.SpacePath(good.id) + ".tmp", "half written");

			// each skipped file is a warning (their order follows the directory listing), never an error
			List<Space> loaded = store.LoadAll();
			Assert.That(loaded.Count, Is.EqualTo(1));
			Assert.That(loaded[0].id, Is.EqualTo(good.id));
			Assert.That(store.IsEmpty, Is.False);

			good.name = "Still saves";
			Assert.That(store.Save(good), Is.True);
			Assert.That(store.LoadAll()[0].name, Is.EqualTo("Still saves"));
		}
	}
}
