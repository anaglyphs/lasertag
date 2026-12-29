using System.IO;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.TextCore.Text;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>Prepares all menu icons in one TextCore atlas at import time.</summary>
	[ScriptedImporter(2, "iconfont")]
	public sealed class IconFontImporter : ScriptedImporter
	{
		private const int FirstIcon = 0xE000;

		public override void OnImportAsset(AssetImportContext context)
		{
			string path = Path.ChangeExtension(context.assetPath, "ttf");
			context.DependsOnArtifact(path);
			Font source = AssetDatabase.LoadAssetAtPath<Font>(path);
			if (source == null) throw new FileNotFoundException("Run Tools/build-icon-font.py", path);

			FontAsset font = FontAsset.CreateFontAsset(source, 128, 20, GlyphRenderMode.SDFAA, 1024, 1024,
				AtlasPopulationMode.Dynamic, false);
			font.name = source.name;
			int count = File.ReadAllLines(context.assetPath).Length;
			char[] characters = new char[count + 1];
			characters[0] = ' ';
			for (int i = 0; i < count; i++) characters[i + 1] = (char)(FirstIcon + i);
			if (!font.TryAddCharacters(new string(characters), out string missing))
				throw new InvalidDataException($"Missing {missing.Length} icons. Check the source font and atlas capacity.");

			// The advanced text generator needs a dynamic asset with its pre-populated atlas intact.
			using SerializedObject settings = new(font);
			settings.FindProperty("m_ClearDynamicDataOnBuild").boolValue = false;
			settings.ApplyModifiedPropertiesWithoutUndo();
			context.AddObjectToAsset("font", font);
			context.AddObjectToAsset("atlas", font.atlasTexture);
			context.AddObjectToAsset("material", font.material);
			context.SetMainObject(font);
		}
	}

	/// <summary>Refreshes a loaded font's cached glyph coordinates after the atlas is repacked.</summary>
	sealed class IconFontPostprocessor : AssetPostprocessor
	{
		private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
		{
			foreach (string path in imported)
			{
				if (path.EndsWith(".iconfont", System.StringComparison.Ordinal) && AssetDatabase.IsMainAssetAtPathLoaded(path))
					AssetDatabase.LoadAssetAtPath<FontAsset>(path).ReadFontAssetDefinition();
			}
		}
	}
}
