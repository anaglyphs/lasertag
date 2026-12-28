using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>One burst on a bullet's shared spark emitter.</summary>
	[CreateAssetMenu(menuName = "LaserTag/Bullet Spark Style")]
	public sealed class BulletSparkStyle : ScriptableObject
	{
		[SerializeField, Min(1)] private int count = 16;
		[SerializeField] private Color tint = Color.white;
		[SerializeField, Tooltip("Minimum and maximum lifetime in seconds.")] private Vector2 lifetime = new(0.1f, 0.5f);
		[SerializeField, Tooltip("Minimum and maximum speed in meters per second.")] private Vector2 speed = new(2f, 6f);
		[SerializeField] private bool spherical;
		[SerializeField, Range(0f, 90f)] private float coneAngle = 30f;
		[SerializeField, Min(0)] private float size = 0.1f;
		[SerializeField] private AnimationCurve sizeOverLifetime = AnimationCurve.Linear(0, 1, 1, 0);
		[SerializeField] private bool scaleBySpeed = true;
		[SerializeField, Min(0)] private float stretch = 4f;

		public float Play(ParticleSystem particles, ParticleSystemRenderer renderer, Color color, int limit = 0)
		{
			particles.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
			ParticleSystem.MainModule main = particles.main;
			main.startColor = tint * color;
			main.startLifetime = new ParticleSystem.MinMaxCurve(lifetime.x, lifetime.y);
			main.startSpeed = new ParticleSystem.MinMaxCurve(speed.x, speed.y);
			main.startSize = size;
			main.maxParticles = limit > 0 ? Mathf.Min(count, limit) : count;

			ParticleSystem.ShapeModule shape = particles.shape;
			shape.shapeType = spherical ? ParticleSystemShapeType.Sphere : ParticleSystemShapeType.Cone;
			shape.angle = coneAngle;
			ParticleSystem.SizeOverLifetimeModule growth = particles.sizeOverLifetime;
			growth.size = new ParticleSystem.MinMaxCurve(1f, sizeOverLifetime);
			ParticleSystem.SizeBySpeedModule sizing = particles.sizeBySpeed;
			sizing.enabled = scaleBySpeed;
			renderer.lengthScale = stretch;

			ParticleSystem.EmissionModule emission = particles.emission;
			emission.SetBurst(0, new ParticleSystem.Burst(0f, new ParticleSystem.MinMaxCurve(main.maxParticles)));
			particles.Play(false);
			return Mathf.Max(lifetime.x, lifetime.y);
		}
	}
}
