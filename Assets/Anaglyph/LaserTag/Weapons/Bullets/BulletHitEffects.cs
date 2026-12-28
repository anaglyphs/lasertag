using UnityEngine;
using UnityEngine.Rendering;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>Shared impact effects that can outlive both the bullet and its target.</summary>
	public sealed class BulletHitEffects : MonoBehaviour
	{
		[SerializeField] private Light flashPrefab;
		[SerializeField] private ParticleSystem deathSparksPrefab;
		private readonly Light[] flashes = new Light[8];
		private int activeFlashes;

		private struct Sparks
		{
			public ParticleSystem observer;
			public ParticleSystem owner;
			public Material ownerMaterial;
			public int count;
		}

		private Sparks[] sparks = System.Array.Empty<Sparks>();
		private Sparks deathSparks;

		public void Initialize(Bullet[] prefabs)
		{
			sparks = new Sparks[prefabs.Length];
			for (int i = 0; i < prefabs.Length; i++)
			{
				sparks[i] = CreateSparks(prefabs[i].GetComponent<BulletVisuals>().ImpactEffect);
			}

			deathSparks = CreateSparks(deathSparksPrefab);
		}

		private Sparks CreateSparks(ParticleSystem prefab)
		{
			// The shotgun limits its burst with the particle cap on the prefab variant.
			int burst = Mathf.RoundToInt(prefab.emission.GetBurst(0).count.constant);
			Sparks set = new()
			{
				count = Mathf.Min(burst, prefab.main.maxParticles),
				observer = CreateEmitter(prefab),
				owner = CreateEmitter(prefab)
			};

			ParticleSystemRenderer renderer = set.owner.GetComponent<ParticleSystemRenderer>();
			set.ownerMaterial = new(renderer.sharedMaterial) { renderQueue = (int)RenderQueue.Overlay };
			set.ownerMaterial.SetFloat("_ZTest", (float)CompareFunction.Always);
			renderer.sharedMaterial = set.ownerMaterial;
			renderer.allowOcclusionWhenDynamic = false;
			return set;
		}

		private void OnDestroy()
		{
			foreach (Sparks set in sparks) Destroy(set.ownerMaterial);
			Destroy(deathSparks.ownerMaterial);
		}

		private ParticleSystem CreateEmitter(ParticleSystem collision)
		{
			// One world-space emitter can play overlapping bursts at different hit points.
			ParticleSystem particles = Instantiate(collision, transform);
			ParticleSystem.MainModule main = particles.main;
			main.simulationSpace = ParticleSystemSimulationSpace.World;
			main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
			main.maxParticles = Mathf.Max(256, main.maxParticles * 8);
			main.loop = true;
			ParticleSystem.EmissionModule emission = particles.emission;
			emission.enabled = false;
			particles.Play();
			return particles;
		}

		public void Burst(int prefabIndex, Vector3 point, Vector3 direction, Color color, bool owner)
		{
			Sparks set = sparks[prefabIndex];
			ParticleSystem particles = owner ? set.owner : set.observer;
			// The collision cone follows local up, normally aligned with the surface normal.
			particles.transform.SetPositionAndRotation(point, Quaternion.FromToRotation(Vector3.up, direction));
			ParticleSystem.MainModule main = particles.main;
			main.startColor = owner ? Color.white : color;
			particles.Emit(set.count);
		}

		public void DeathBurst(Vector3 point, bool killer)
		{
			ParticleSystem particles = killer ? deathSparks.owner : deathSparks.observer;
			particles.transform.position = point;
			particles.Emit(deathSparks.count);
		}

		public void Flash(Vector3 point)
		{
			// Nearby pellets share one flash so a shotgun blast doesn't stack lights.
			for (int i = 0; i < activeFlashes; i++)
				if ((flashes[i].transform.position - point).sqrMagnitude < 0.16f) return;

			if (activeFlashes == flashes.Length) return;
			Light light = flashes[activeFlashes] ??= Instantiate(flashPrefab, transform);
			light.transform.position = point;
			light.enabled = true;
			activeFlashes++;
			if (activeFlashes == 1) EndFlashes().RunUntilCancelled();
		}

		private async Awaitable EndFlashes()
		{
			await Awaitable.EndOfFrameAsync(destroyCancellationToken);
			for (int i = 0; i < activeFlashes; i++) flashes[i].enabled = false;
			activeFlashes = 0;
		}
	}
}
