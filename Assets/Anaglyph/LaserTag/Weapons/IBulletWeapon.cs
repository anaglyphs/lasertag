using UnityEngine;

namespace Anaglyph.LaserTag.Weapons
{
	/// <summary>A weapon whose bullets travel along its current barrel direction.</summary>
	public interface IBulletWeapon : IWeapon
	{
		Transform Muzzle { get; }
	}
}
