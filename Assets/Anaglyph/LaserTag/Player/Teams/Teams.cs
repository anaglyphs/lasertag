using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.LaserTag.Player.Teams
{
	public static class Teams
	{
		public const byte NumTeams = 3;

		public const byte Red = 1;
		public const byte Blue = 2;

		public static readonly Color[] Colors = new Color[]
		{
			Color.white, // blank team	
			new Color32(0xFF, 0x2F, 0x00, 0xFF),
			new Color32(0x00,0x7F, 0xFF, 0xFF),
		};

		public static readonly string[] TeamNames = new string[]
		{
			"None",
			"Red",
			"Blue",
		};
	}

	/// <summary>One tint per team and source material, shared for the lifetime of the renderers using it.</summary>
	internal sealed class TeamMaterials
	{
		private static readonly Dictionary<Material, TeamMaterials> palettes = new();
		private readonly Material source;
		private readonly Material[] tints = new Material[Teams.NumTeams];
		private int users;

		private TeamMaterials(Material source) => this.source = source;

		public static TeamMaterials Acquire(Material source)
		{
			if (!palettes.TryGetValue(source, out TeamMaterials palette))
			{
				palette = new TeamMaterials(source);
				palettes.Add(source, palette);
			}
			palette.users++;
			return palette;
		}

		public Material For(byte team)
		{
			if (tints[team]) return tints[team];
			Material tint = new(source)
			{
				name = $"{source.name} ({Teams.TeamNames[team]})",
				hideFlags = HideFlags.DontSave
			};
			if (tint.HasProperty("_Color")) tint.SetColor("_Color", Teams.Colors[team]);
			if (tint.HasProperty("_BaseColor")) tint.SetColor("_BaseColor", Teams.Colors[team]);
			tints[team] = tint;
			return tint;
		}

		public void Release(Renderer renderer)
		{
			if (renderer && renderer.sharedMaterial && System.Array.IndexOf(tints, renderer.sharedMaterial) >= 0)
				renderer.sharedMaterial = source;
			if (--users != 0) return;
			palettes.Remove(source);
			foreach (Material tint in tints)
				if (tint) Object.Destroy(tint);
		}
	}
}
