using Anaglyph.Rendering;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>One shooter-local X anchored to the impact, with both dimensions measured in eye heights.</summary>
	[System.Serializable]
	public sealed class HitMarker
	{
		[SerializeField, Range(0.01f, 1)] private float hitSpan = 0.2f;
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
			float halfHeight = (camera.orthographic ? 1 : center.z) / Mathf.Abs(projection.m11);
			// Each arm of a kill marker reaches the edge even for an off-centre impact.
			float extent = halfHeight * (kill ? 2.2f : hitSpan);
			Vector3 right = camera.transform.right * extent;
			Vector3 up = camera.transform.up * extent;
			float pixels = Mathf.Max(1, strokeWidth * camera.pixelHeight);
			lines ??= new IndicatorRenderer();
			lines.DrawLine(camera, point - right - up, point + right + up, Color.white, pixels, depthTest: false);
			lines.DrawLine(camera, point - right + up, point + right - up, Color.white, pixels, depthTest: false);
		}
	}
}
