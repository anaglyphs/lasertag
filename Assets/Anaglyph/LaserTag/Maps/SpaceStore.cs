using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace Anaglyph.LaserTag.Maps
{
	/// <summary>
	/// The space files in one directory: <c>&lt;id&gt;.json</c> for a space, <c>&lt;id&gt;.vmap</c> for its visual map,
	/// <c>&lt;id&gt;.envscan</c> for its environment scan and one
	/// <c>vocabulary.vvoc</c> for the catalog. Only maps with objects are kept, and only the
	/// spaces <see cref="Keeps"/> says. Every write goes to a <c>.tmp</c> file first and
	/// replaces the old one. One unreadable file is skipped and logged; it never makes the
	/// rest of the catalog unavailable.
	/// </summary>
	public sealed class SpaceStore
	{
		public const string CatalogFolder = "spaces-v3";
		public const string VocabularyFile = "vocabulary.vvoc";
		// files of tag anchors that versions with tag alignment left beside a space: never a space, deleted with it
		private const string PrivateSuffix = ".private.json";
		private const string VisualMapExtension = ".vmap";
		private const string EnvScanExtension = ".envscan";
		private const string BackupSuffix = ".replace-backup";

		public string Directory { get; }
		internal event Action<string> VisualMapDeletionRequested = delegate { };
		internal event Action<string> EnvScanDeletionRequested = delegate { };

		public SpaceStore(string directory)
		{
			Directory = directory ?? throw new ArgumentNullException(nameof(directory));
			RecoverInterruptedReplacements();
		}

		private void RecoverInterruptedReplacements()
		{
			if (!System.IO.Directory.Exists(Directory)) return;
			string[] backups;
			try
			{
				backups = System.IO.Directory.GetFiles(Directory, "*" + BackupSuffix);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				Debug.LogException(e);
				return;
			}
			foreach (string backup in backups)
			{
				string path = backup.Substring(0, backup.Length - BackupSuffix.Length);
				if (Path.GetFileName(path) != VocabularyFile &&
					(!Space.ValidId(Path.GetFileNameWithoutExtension(path)) ||
					 Path.GetExtension(path) is not (".json" or VisualMapExtension or EnvScanExtension))) continue;
				try
				{
					if (!File.Exists(path)) File.Move(backup, path);
					else File.Delete(backup);
				}
				catch (Exception e) when (e is IOException or UnauthorizedAccessException)
				{
					Debug.LogException(e);
				}
			}
		}

		/// <summary>Every space is kept, whatever is in it: for simulation, whose spaces are only ever visual maps.</summary>
		public bool KeepsEverySpace { get; set; }

		/// <summary>Whether the space is worth a file: objects are placed in it.</summary>
		public bool Keeps(Space space) => KeepsEverySpace || space.HasPlacedObjects;

#if UNITY_EDITOR
		/// <summary>Set: the catalog a test plays from, whichever build profile is active.</summary>
		public static string DirectoryForTests;
		public static string DefaultDirectory => DirectoryForTests ?? Path.Combine(Application.persistentDataPath, CatalogFolder);
#else
		public static string DefaultDirectory => Path.Combine(Application.persistentDataPath, CatalogFolder);
#endif

		public string SpacePath(string id) => Path.Combine(Directory, id + ".json");
		private string PrivatePath(string id) => Path.Combine(Directory, id + PrivateSuffix);
		public string VisualMapPath(string id) => Path.Combine(Directory, id + VisualMapExtension);
		public string EnvScanPath(string id) => Path.Combine(Directory, id + EnvScanExtension);
		public string VocabularyPath => Path.Combine(Directory, VocabularyFile);

		public bool HasVisualMap(string id) => Space.ValidId(id) && File.Exists(VisualMapPath(id));

		/// <summary>Whether any space file is in the directory, however readable.</summary>
		public bool IsEmpty
		{
			get
			{
				if (!System.IO.Directory.Exists(Directory)) return true;
				foreach (string path in System.IO.Directory.GetFiles(Directory, "*.json"))
					if (!path.EndsWith(PrivateSuffix, StringComparison.Ordinal)) return false;
				return true;
			}
		}

		/// <summary>Every readable space that is kept, most recently used first, without its empty maps.</summary>
		public List<Space> LoadAll()
		{
			List<Space> result = new();
			if (!System.IO.Directory.Exists(Directory)) return result;
			string[] paths;
			try { paths = System.IO.Directory.GetFiles(Directory, "*.json"); }
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				Debug.LogException(e);
				return result;
			}
			foreach (string path in paths)
			{
				if (path.EndsWith(PrivateSuffix, StringComparison.Ordinal)) continue;
				Space space = ReadSpace(path);
				if (space != null) result.Add(space);
			}
			result.Sort((a, b) => a.lastUsed == b.lastUsed ? string.CompareOrdinal(a.id, b.id) : b.lastUsed.CompareTo(a.lastUsed));
			return result;
		}

		private Space ReadSpace(string path)
		{
			string expectedId = Path.GetFileNameWithoutExtension(path);
			Space space;
			try
			{
				space = JsonUtility.FromJson<Space>(File.ReadAllText(path));
			}
			catch (Exception e)
			{
				Debug.LogWarning($"[{nameof(SpaceStore)}] skipped unreadable space file {path}: {e.GetType().Name}: {e.Message}");
				return null;
			}
			if (space == null || space.id != expectedId || !Space.ValidId(space.id))
			{
				Debug.LogWarning($"[{nameof(SpaceStore)}] skipped {path}: it does not describe space {expectedId}");
				return null;
			}
			space.Sanitize();
			space.maps.RemoveAll(map => !map.HasObjects);
			return Keeps(space) ? space : null;
		}

		/// <summary>Writes the space with its maps that have objects. A space that is not kept is not written: whatever was saved of it is removed.</summary>
		public bool Save(Space space)
		{
			if (space == null) throw new ArgumentNullException(nameof(space));
			if (!Space.ValidId(space.id)) throw new ArgumentException("A space needs a valid id to be saved.", nameof(space));
			if (!Keeps(space)) return Delete(space.id);
			Space kept = space;
			if (space.maps.Exists(map => !map.HasObjects))
			{
				kept = space.Copy();
				kept.maps.RemoveAll(map => !map.HasObjects);
			}
			return WriteAtomically(SpacePath(space.id), JsonUtility.ToJson(kept, true));
		}

		/// <summary>Removes the space, its visual map and its scan. True when nothing of it is left.</summary>
		public bool Delete(string id)
		{
			if (!Space.ValidId(id)) return false;
			bool success = DeleteVisualMap(id);
			EnvScanDeletionRequested.Invoke(id);
			success &= DeleteWithTemps(id, EnvScanExtension);
			foreach (string path in new[] { SpacePath(id) + BackupSuffix, SpacePath(id), SpacePath(id) + ".tmp", PrivatePath(id), PrivatePath(id) + ".tmp" })
				success &= TryDelete(path);
			return success;
		}

		private static bool TryDelete(string path)
		{
			try
			{
				File.Delete(path);
				return true;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				Debug.LogException(e);
				return false;
			}
		}

		/// <summary>Removes a space's visual map and any temp file a write left, leaving the space. True when none is left.</summary>
		public bool DeleteVisualMap(string id)
		{
			if (!Space.ValidId(id)) return false;
			VisualMapDeletionRequested.Invoke(id);
			return DeleteWithTemps(id, VisualMapExtension);
		}

		private bool DeleteWithTemps(string id, string extension)
		{
			string path = Path.Combine(Directory, id + extension);
			bool success = TryDelete(path + BackupSuffix);
			success &= TryDelete(path);
			if (!System.IO.Directory.Exists(Directory)) return success;
			try
			{
				foreach (string temp in System.IO.Directory.GetFiles(Directory, id + extension + ".*tmp")) success &= TryDelete(temp);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				Debug.LogException(e);
				success = false;
			}
			return success;
		}

		/// <summary>Writes a <c>.tmp</c> file beside the target and replaces the target with it.</summary>
		public static bool WriteAtomically(string path, string text)
		{
			string temp = path + ".tmp";
			try
			{
				System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path));
				using (FileStream stream = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
				using (StreamWriter writer = new(stream, new UTF8Encoding(false)))
				{
					writer.Write(text);
					writer.Flush();
					stream.Flush(true);
				}
				ReplaceFile(temp, path);
				return true;
			}
			catch (Exception e)
			{
				Debug.LogException(e);
				return false;
			}
		}

		/// <summary>Moves <paramref name="temp"/> over <paramref name="path"/>; the temp file survives a failure.</summary>
		public static void ReplaceFile(string temp, string path)
		{
			if (!File.Exists(path))
			{
				File.Move(temp, path);
				return;
			}
			try
			{
				File.Replace(temp, path, null);
				return;
			}
			catch (NotSupportedException)
			{
				// Both renames stay on the same volume. A restart between them restores the old file.
				string backup = path + BackupSuffix;
				File.Move(path, backup);
				try
				{
					File.Move(temp, path);
				}
				catch
				{
					if (!File.Exists(path)) File.Move(backup, path);
					throw;
				}
				TryDelete(backup);
			}
		}
	}
}
