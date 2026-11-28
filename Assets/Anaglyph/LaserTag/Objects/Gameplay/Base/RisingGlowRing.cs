using UnityEngine;

namespace Anaglyph.LaserTag.Objects.Gameplay.Base
{
	[ExecuteAlways]
	[RequireComponent(typeof(Renderer))]
	public class RisingGlowRing : MonoBehaviour
	{
		private static readonly int BrightnessID = Shader.PropertyToID("_Brightness");

		[SerializeField] private float riseHeight = 2f;
		[SerializeField, Min(0.01f)] private float riseSeconds = 4f;
		[SerializeField, Range(0f, 1f)] private float cycleOffset = 0f;
		[SerializeField, Range(0.001f, 1f)] private float fadeInShare = 0.1f;
		[SerializeField] private float peakIntensity = 1f;

		public float Visibility { get; set; } = 1;

		private new Renderer renderer;
		private MaterialPropertyBlock propertyBlock;

		private void OnEnable()
		{
			renderer = GetComponent<Renderer>();
			propertyBlock = new MaterialPropertyBlock();
		}

		private void LateUpdate()
		{
			float cycle = Mathf.Repeat(Time.time / riseSeconds + cycleOffset, 1f);

			Vector3 position = transform.localPosition;
			position.y = cycle * riseHeight;
			transform.localPosition = position;

			float fadeOut = 1f - cycle;
			float intensity = Visibility * peakIntensity * Mathf.Clamp01(cycle / fadeInShare) * fadeOut * fadeOut;

			renderer.enabled = Visibility > 0;

			// the block also holds the colour from TeamColorer
			renderer.GetPropertyBlock(propertyBlock);
			propertyBlock.SetFloat(BrightnessID, intensity);
			renderer.SetPropertyBlock(propertyBlock);
		}
	}
}
