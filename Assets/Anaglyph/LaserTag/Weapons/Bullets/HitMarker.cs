using System;
using Anaglyph.Rendering;
using UnityEngine;
using UnityEngine.Serialization;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>Four arms for a hit and eight for a kill, leaving the impact visible to the shooter.</summary>
	[System.Serializable]
	public sealed class HitMarker
	{
		private static readonly Color KillColor = new Color32(255, 76, 68, 255);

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
		public event Action<bool, float> Shown = delegate { };

		public void Show(Vector3 impact, bool killed, float healthFraction)
		{
			// The death and its final hit can arrive in either order.
			if (!killed && kill && Active) return;
			point = impact;
			kill = killed;
			expires = Time.unscaledTime + (kill ? killSeconds : hitSeconds);
			Shown.Invoke(kill, healthFraction);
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
			float reach = eyeHeight * Mathf.Max(2f, Mathf.Abs(projection.m11 / projection.m00));
			Vector3 right = camera.transform.right;
			Vector3 up = camera.transform.up;
			Color color = kill ? KillColor : Color.white;
			float pixels = Mathf.Max(1, strokeWidth * camera.pixelHeight);
			lines ??= new IndicatorRenderer();
			DrawAxis((right + up).normalized);
			DrawAxis((right - up).normalized);
			if (kill)
			{
				DrawAxis(right);
				DrawAxis(up);
			}

			void DrawAxis(Vector3 direction)
			{
				Vector3 inner = direction * (eyeHeight * gapRadius);
				Vector3 outer = direction * reach;
				lines.DrawLine(camera, point + inner, point + outer, color, pixels, depthTest: false);
				lines.DrawLine(camera, point - inner, point - outer, color, pixels, depthTest: false);
			}
		}
	}
}
