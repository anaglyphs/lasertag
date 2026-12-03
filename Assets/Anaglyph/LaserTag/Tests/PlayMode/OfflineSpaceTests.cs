using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Anaglyph.LaserTag.MapEditor;
using Anaglyph.LaserTag.Maps;
using Anaglyph.Netcode.SyncVariables;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Space = Anaglyph.LaserTag.Maps.Space;

namespace Anaglyph.LaserTag.Tests.PlayMode
{
	/// <summary>
	/// The offline path in the main scene, as the editor runs it: a space is created, visual
	/// alignment starts, a placed object survives a save and a reload, and everything the test
	/// made is deleted again. Whether it actually aligns depends on the simulated room, so that
	/// is not asserted.
	/// </summary>
	public class OfflineSpaceTests
	{
		private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
		private readonly List<string> created = new();
		private string shownBefore;

		[UnityTest]
		public IEnumerator SpacesLoadEditSaveAndAlignOffline()
		{
			// the main scene's menus throw in a batch editor without a display; this test is about the map layer
			LogAssert.ignoreFailingMessages = true;
			yield return SceneManager.LoadSceneAsync("MainScene");
			float deadline = Time.realtimeSinceStartup + 30f;
			while ((SpaceManager.Instance == null || SpaceManager.Instance.Space == null) && Time.realtimeSinceStartup < deadline) yield return null;
			SpaceManager manager = SpaceManager.Instance;
			Assert.That(manager, Is.Not.Null, "the map manager is in the main scene");
			Assert.That(manager.Space, Is.Not.Null, "startup shows a space in the editor");
			Assume.That(manager.Role, Is.Not.EqualTo(SpaceRole.Client));
			shownBefore = manager.Space.id;
			bool shownBeforeIsSaved = Saved(manager, shownBefore) != null;
			ColocationManager colocation = ColocationManager.Instance;
			// the rules a headset saves by: simulation keeps every space
			bool keptEverySpace = manager.Store.KeepsEverySpace;
			manager.Store.KeepsEverySpace = false;
			try
			{
				// a new space has one empty map, and is neither listed nor on disk
				Assert.That(manager.NewSpace(), Is.True);
				Space space = manager.Space;
				created.Add(space.id);
				Assert.That(manager.Map, Is.Not.Null);
				Assert.That(manager.Map.HasObjects, Is.False);
				Assert.That(space.maps.Count, Is.EqualTo(1));
				Assert.That(Saved(manager, space.id), Is.Null);
				Assert.That(manager.Spaces, Has.No.Member(space));
				yield return null;
				Assert.That(colocation.VisualProvider.IsRunning, Is.True);

				// the space's map is kept once an object is placed in it, and its space with it
				MapObject prefab = FirstPrefab(manager);
				Assert.That(prefab, Is.Not.Null, "the object database has a placeable prefab");
				Object.Instantiate(prefab.gameObject, new Vector3(2, 0, 3), Quaternion.Euler(0, 45, 0));
				manager.ObjectsEdited();
				yield return null;
				Assert.That(manager.Spaces, Has.Member(space));
				Assert.That(manager.Save(), Is.True);
				Assert.That(Reload(manager, space.id).maps[0].objects.Count, Is.EqualTo(1));
				Assert.That(Reload(manager, space.id).maps[0].objects[0].prefabId, Is.EqualTo(prefab.PrefabId));

				// teardown is not an edit: objects destroyed without one leave the map as it was
				Object.Destroy(MapObject.All[0].gameObject);
				yield return null;
				Assert.That(MapObject.All.Count, Is.Zero);
				Assert.That(manager.Save(), Is.True);
				Assert.That(Reload(manager, space.id).maps[0].objects.Count, Is.EqualTo(1), "a destroyed object stays in the saved map");

				Assert.That(manager.NewSpace(), Is.True);
				created.Add(manager.Space.id);
				yield return null;
				Assert.That(MapObject.All.Count, Is.Zero, "another space shows no map");
				Assert.That(manager.LoadSpace(space.id), Is.True);
				yield return null;
				Assert.That(manager.Space, Is.SameAs(space));
				Assert.That(MapObject.All.Count, Is.EqualTo(1), "the saved object is instantiated again");

				// a rename lands in the file; a second map left empty is in neither the file nor the space
				Map first = manager.Map;
				Assert.That(manager.NewMap(), Is.True);
				Assert.That(manager.RenameMap("Smoke test map"), Is.True);
				Assert.That(manager.RenameSpace("Smoke test space"), Is.True);
				Space reloaded = Reload(manager, space.id);
				Assert.That(reloaded.name, Is.EqualTo("Smoke test space"));
				Assert.That(reloaded.maps.Count, Is.EqualTo(1));
				Assert.That(manager.LoadMap(first.id), Is.True);
				Assert.That(space.maps.Count, Is.EqualTo(1));

				if (manager.Role == SpaceRole.Offline)
				{
					string frame = space.frameId;
					Assert.That(manager.ResetAlignment(), Is.True);
					Assert.That(space.frameId, Is.Not.EqualTo(frame));
				}
			}
			finally
			{
				// the shown space cannot be deleted while a session is up (the editor may auto-host), so leave it first
				if (shownBefore != null && !created.Contains(shownBefore)) manager.LoadSpace(shownBefore);
				foreach (string id in created) manager.DeleteSpace(id);
				manager.Store.KeepsEverySpace = keptEverySpace;
				LogAssert.ignoreFailingMessages = false;
			}
			foreach (string id in created)
				Assert.That(new SpaceStore(manager.Store.Directory).LoadAll().Exists(s => s.id == id), Is.False, "deleted spaces leave no file");
			if (shownBeforeIsSaved) Assert.That(manager.Space?.id, Is.EqualTo(shownBefore), "the space shown before the test is shown again");
		}

		private static Space Saved(SpaceManager manager, string id) => new SpaceStore(manager.Store.Directory).LoadAll().Find(s => s.id == id);

		private static Space Reload(SpaceManager manager, string id)
		{
			Space space = Saved(manager, id);
			Assert.That(space, Is.Not.Null, "the space is on disk");
			return space;
		}

		private static MapObject FirstPrefab(SpaceManager manager)
		{
			var database = (MapObjectDatabase)typeof(SpaceManager).GetField("objectDatabase", Private).GetValue(manager);
			foreach (MapObjectDatabase.Category category in database.Categories)
				foreach (MapObjectDatabase.Entry entry in category.Objects)
					if (entry.Prefab != null && !entry.DebugOnly) return entry.Prefab;
			return null;
		}
	}
}
