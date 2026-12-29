using Anaglyph.Rendering;
using UnityEngine;
using UnityEngine.Serialization;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>A full-view X that leaves the impact visible to the shooter.</summary>
	[System.Serializable]
	public sealed class HitMarker
	{
		[FormerlySerializedAs("hitSpan")]
		[SerializeField, Range(0.01f, 0.5f), Tooltip("Distance from the impact to each arm, as a fraction of eye height.")]
		private float gapRadius = 0.15f;
		[SerializeField, Range(0.001f, 0.03f)] private float strokeWidth = 0.009f;
		[SerializeField, Min(0)] private float hitSeconds = 0.1f;
		[SerializeField, Min(0)] private float killSeconds = 0.17f;

		private IndicatorRenderer lines;
		private Vector3 point;
		private bool kill;
		private float expires;

		public bool Active => Time.unscaledTime < expires;

		public void Show(Vector3 impact, bool killed)
		{
			// The death and its final hit can arrive in either order.
			if (!killed && kill && Active) return;
			point = impact;
			kill = killed;
			expires = Time.unscaledTime + (kill ? killSeconds : hitSeconds);
		}

		public void Clear() => expires = 0;

		public void Draw(Camera camera)
		{
			Vector3 center = camera.WorldToViewportPoint(point);
			if (center.z <= camera.nearClipPlane || center.x < 0 || center.x > 1 || center.y < 0 || center.y > 1)
				return;

			Matrix4x4 projection = camera.stereoEnabled
				? camera.GetStereoProjectionMatrix(Camera.StereoscopicEye.Left)
				: camera.projectionMatrix;
			float eyeHeight = 2f * (camera.orthographic ? 1 : center.z) / Mathf.Abs(projection.m11);
			Vector3 rising = (camera.transform.right + camera.transform.up).normalized * eyeHeight;
			Vector3 falling = (camera.transform.right - camera.transform.up).normalized * eyeHeight;
			Color color = kill ? Color.red : Color.white;
			float pixels = Mathf.Max(1, strokeWidth * camera.pixelHeight);
			lines ??= new IndicatorRenderer();
			DrawArm(rising);
			DrawArm(-rising);
			DrawArm(falling);
			DrawArm(-falling);

			void DrawArm(Vector3 diagonal)
			{
				// Two eye heights along a diagonal reach past the viewport even from an edge.
				lines.DrawLine(camera, point + diagonal * gapRadius, point + diagonal * 2f, color, pixels, depthTest: false);
			}
		}
	}
}
