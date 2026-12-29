using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Walls;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons
{
	/// <summary>
	/// Whether a weapon's muzzle is in or through a virtual wall, where it must not fire. A muzzle wrapped around a
	/// wall's end stays free, so shots around corners work; one pushed through is freed when pulled back or seen
	/// from the eye.
	/// </summary>
	public sealed class MuzzleWallCheck
	{
		private readonly Transform muzzle;
		private readonly WallPassage passage = new();

		public MuzzleWallCheck(Transform muzzle) => this.muzzle = muzzle;

		public bool IsBlocked
		{
			get
			{
				Track();
				return passage.Where != WallPassage.Place.Clear;
			}
		}

		/// <summary>Call every frame the weapon is held.</summary>
		public void Track()
		{
			Transform head = LocalRig.Instance != null ? LocalRig.Instance.Head : null;
			// Muzzle paths stay in world space. A correction must not push a gun through cover.
			passage.Track(muzzle.position, head != null ? head.position : (Vector3?)null);
		}
	}
}
