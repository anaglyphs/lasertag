using System.Collections.Generic;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Explosions
{
	/// <summary>
	/// A local, purely visual explosion: a strobing flash of point light that lights the scanned
	/// room, and bursts of flame and spark particles, all in one colour. Instances are pooled per
	/// prefab and outlive whatever set them off.
	/// </summary>
	public class Explosion : MonoBehaviour
	{
		private static readonly Dictionary<Explosion, Stack<Explosion>> idleByPrefab = new();

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics() => idleByPrefab.Clear();

		[SerializeField] private Light flashLight;
		[SerializeField, Min(0)] private float lightIntensity = 8f;
		[SerializeField, Tooltip("Light intensity over the light's life, from 1 down to 0.")]
		private AnimationCurve lightOverLife = new(new Keyframe(0, 1, 0, -12), new Keyframe(0.15f, 0.25f), new Keyframe(1, 0));
		[SerializeField, Min(0.05f)] private float lightSeconds = 0.6f;
		[SerializeField, Range(0, 1), Tooltip("How far the light strobes below its curve.")]
		private float lightFlicker = 0.6f;
		[SerializeField, Min(0)] private float lightFlickerRate = 40f;
		[SerializeField, Range(0, 1), Tooltip("Share of the light's life it takes to cool from white to the explosion's colour.")]
		private float lightWhiteFraction = 0.2f;
		[SerializeField, Min(0), Tooltip("Light range as a multiple of the blast radius.")]
		private float lightRangeScale = 2.5f;

		[SerializeField, Tooltip("Burst on play, tinted with the explosion's colour and scaled with its radius.")]
		private ParticleSystem[] particles = { };
		[SerializeField, Min(0.1f), Tooltip("Blast radius the particle systems are authored for.")]
		private float authoredRadius = 2.5f;

		private Explosion prefab;
		private Color color;
		private float flickerSeed;
		private float startTime;

		public static void Play(Explosion prefab, Vector3 position, float radius, Color color)
		{
			if (!idleByPrefab.TryGetValue(prefab, out Stack<Explosion> idle))
				idleByPrefab[prefab] = idle = new Stack<Explosion>();

			Explosion explosion = null;
			while (explosion == null && idle.Count > 0)
				explosion = idle.Pop(); // skips any destroyed with their scene

			if (explosion == null)
			{
				explosion = Instantiate(prefab);
				explosion.prefab = prefab;
			}

			explosion.Begin(position, radius, color);
		}

		private void Begin(Vector3 position, float radius, Color color)
		{
			transform.SetPositionAndRotation(position, Random.rotation);
			transform.localScale = Vector3.one * (radius / authoredRadius);
			gameObject.SetActive(true);
			startTime = Time.time;
			this.color = color;
			flickerSeed = Random.Range(0f, 100f);

			flashLight.range = radius * lightRangeScale;

			foreach (ParticleSystem system in particles)
			{
				ParticleSystem.MainModule main = system.main;
				Color start = color;
				start.a = main.startColor.color.a;
				main.startColor = start;
				system.Clear(true);
				system.Play(true);
			}

			Animate(0);
		}

		private void Update() => Animate(Time.time - startTime);

		private void Animate(float age)
		{
			float lightProgress = age / lightSeconds;
			bool lit = LasertagSettings.LightEffectsEnabled && lightProgress < 1;
			if (flashLight.enabled != lit) flashLight.enabled = lit;
			if (lit)
			{
				float strobe = 1 - lightFlicker * Mathf.PerlinNoise(age * lightFlickerRate, flickerSeed);
				flashLight.intensity = lightIntensity * lightOverLife.Evaluate(lightProgress) * strobe;
				flashLight.color = Color.Lerp(Color.white, color, lightProgress / Mathf.Max(lightWhiteFraction, 0.001f));
				return;
			}

			foreach (ParticleSystem system in particles)
				if (system.IsAlive(true))
					return;

			Finish();
		}

		private void Finish()
		{
			gameObject.SetActive(false);
			if (prefab != null && idleByPrefab.TryGetValue(prefab, out Stack<Explosion> idle))
				idle.Push(this);
			else
				Destroy(gameObject);
		}
	}
}
