#if UNITY_EDITOR
using System.IO;
using System.Text.RegularExpressions;
using ParrelSync;
using UnityEngine;

namespace Anaglyph.XR
{
	/// <summary>
	/// Which simulated player this editor is: the main one, or a joiner, which is a ParrelSync clone
	/// of the project or one of Multiplayer Play Mode's virtual players.
	/// </summary>
	public static class SimPlayer
	{
		public static bool IsMainEditor => Unity.Multiplayer.PlayMode.CurrentPlayer.IsMainEditor && !ClonesManager.IsClone();

		private static bool IsVirtualPlayer => !Unity.Multiplayer.PlayMode.CurrentPlayer.IsMainEditor;

		/// <summary>The main project's folder, from any of its players. A virtual player's own is Library/VP/&lt;id&gt; inside it.</summary>
		public static string ProjectRoot => IsVirtualPlayer
			? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "..", ".."))
			: ClonesManager.GetOriginalProjectPath();

		private static int number;

		/// <summary>1 for the main editor, 2 for a ParrelSync clone, and for a virtual player the number Multiplayer Play Mode gives it (Player 2 is 2).</summary>
		public static int Number
		{
			get
			{
				if (number == 0) number = IsVirtualPlayer ? VirtualPlayerNumber() : IsMainEditor ? 1 : 2;
				return number;
			}
		}

		// Library/VP/SystemData.json lists each virtual project's id under its player's index
		private static int VirtualPlayerNumber()
		{
			string id = Path.GetFileName(Path.GetDirectoryName(Application.dataPath)).Replace("mppm", "");
			string players = Path.Combine(ProjectRoot, "Library", "VP", "SystemData.json");
			if (!File.Exists(players)) return 2;
			Match match = Regex.Match(File.ReadAllText(players), "\"Index\"\\s*:\\s*(\\d+)(?:(?!\"Index\")[\\s\\S])*?\"m_Id\"\\s*:\\s*\"" + Regex.Escape(id) + "\"");
			return match.Success ? int.Parse(match.Groups[1].Value) : 2;
		}
	}
}
#endif
