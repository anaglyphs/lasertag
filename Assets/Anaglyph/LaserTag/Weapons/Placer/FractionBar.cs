using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Placers
{
	/// <summary>Shrinks along its local x to show a fraction from 1 to 0, such as remaining health.</summary>
	public class FractionBar : MonoBehaviour
	{
		private Vector3 fullScale;

		private void Awake() => fullScale = transform.localScale;

		public void SetFraction(float fraction)
		{
			Vector3 scale = fullScale;
			scale.x *= Mathf.Clamp01(fraction);
			transform.localScale = scale;
		}
	}
}
