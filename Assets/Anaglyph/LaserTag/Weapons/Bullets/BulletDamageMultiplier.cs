using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>Scales direct bullet damage on this collider without affecting area damage.</summary>
	[RequireComponent(typeof(Collider))]
	public sealed class BulletDamageMultiplier : MonoBehaviour
	{
		[Min(0)] public float multiplier = 1;
	}
}
