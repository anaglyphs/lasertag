using System;
using System.Collections.Generic;
using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR;
using UnityEngine;
using UnityEngine.Pool;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>
	/// Fires bullets as local pooled objects. A shot reaches the other headsets as one small message and
	/// each flies its own copy. The shooter requests damage and the target confirms the impact to everyone.
	/// </summary>
	[RequireComponent(typeof(BulletHitEffects))]
	public class BulletPool : MonoBehaviour
	{
		public static BulletPool Instance { get; private set; }
		public event Action<ulong, Bullet.ShotData> ShotLaunched = delegate { };

		[Tooltip("Every bullet a weapon may fire. Shots name their bullet by its place in this list, so it must match on every headset.")]
		[SerializeField] private Bullet[] prefabs = Array.Empty<Bullet>();
		[SerializeField, Min(0)] private int prewarmPerPrefab = 20;
		[SerializeField] private HitMarker hitMarker = new();
		private BulletHitEffects hitEffects;

		private struct ShotMessage
		{
			public Bullet.ShotData shot;
			public ushort shotId;
			public byte prefabIndex;
		}

		private static readonly SyncEvent<ShotMessage> shotEvent = new("bullets.shot", EventRoute.Direct);

		private ObjectPool<Bullet>[] pools;
		private readonly Dictionary<(ulong owner, ushort shotId), Bullet> flying = new();
		private ushort nextShotId;

		private void Awake()
		{
			Instance = this;
			hitEffects = GetComponent<BulletHitEffects>();
			hitEffects.Initialize(prefabs);

			pools = new ObjectPool<Bullet>[prefabs.Length];
			for (int i = 0; i < prefabs.Length; i++)
				pools[i] = CreatePool(i);

			shotEvent.Register();
			shotEvent.Received += OnShotReceived;
		}

		private void OnDestroy()
		{
			shotEvent.Received -= OnShotReceived;
			shotEvent.Unregister();
		}

		private ObjectPool<Bullet> CreatePool(int prefabIndex)
		{
			Bullet prefab = prefabs[prefabIndex];
			ObjectPool<Bullet> pool = new(
				() =>
				{
					Bullet bullet = Instantiate(prefab, transform);
					bullet.PrefabIndex = prefabIndex;
					return bullet;
				},
				bullet => bullet.gameObject.SetActive(true),
				bullet => bullet.gameObject.SetActive(false),
				bullet =>
				{
					// the editor clears every pool on leaving play mode, after the scene has destroyed its bullets
					if (bullet) Destroy(bullet.gameObject);
				},
				defaultCapacity: prewarmPerPrefab);

			Bullet[] prewarmed = new Bullet[prewarmPerPrefab];
			for (int i = 0; i < prewarmed.Length; i++) prewarmed[i] = pool.Get();
			foreach (Bullet bullet in prewarmed) pool.Release(bullet);
			return pool;
		}

		/// <param name="prefab">A bullet prefab listed in this pool.</param>
		/// <param name="groupSize">Bullets fired together that share one light, such as a shotgun blast.</param>
		/// <param name="hitsShooter">For shots fired by something other than the shooter's body, such as a turret.</param>
		/// <param name="firingBot">The local bot to exclude from its own shot on the simulating peer.</param>
		public ushort Fire(GameObject prefab, Ray ray, ushort groupId = 0, ushort groupSize = 1,
			bool hitsShooter = false, Transform firingBot = null)
		{
			int prefabIndex = IndexOf(prefab);
			ShotMessage message = new()
			{
				shot = new Bullet.ShotData
				{
					ray = ray,
					serverTimeShot = SharedNetworkTime.TimeAsFloat,
					groupId = groupId,
					groupSize = groupSize,
					hitsShooter = hitsShooter || firingBot != null,
					fromBot = firingBot != null,
				},
				shotId = nextShotId++,
				prefabIndex = (byte)prefabIndex,
			};

			Launch(SyncBus.LocalClientId, message, firingBot);
			shotEvent.Raise(message);
			return message.shotId;
		}

		private int IndexOf(GameObject prefab)
		{
			for (int i = 0; i < prefabs.Length; i++)
				if (prefabs[i].gameObject == prefab)
					return i;

			throw new ArgumentException($"{prefab.name} is not listed in the {nameof(BulletPool)}", nameof(prefab));
		}

		private void OnShotReceived(ulong sender, ShotMessage message)
		{
			// the shooter launched its own copy when firing
			if (sender == SyncBus.LocalClientId || message.prefabIndex >= pools.Length) return;
			Launch(sender, message);
		}

		private void Launch(ulong owner, ShotMessage message, Transform firingBot = null)
		{
			Bullet bullet = pools[message.prefabIndex].Get();
			flying[(owner, message.shotId)] = bullet;
			bullet.Launch(owner, message.shotId, message.shot, firingBot);
			ShotLaunched.Invoke(owner, message.shot);
		}

		public void ShowHit(ProjectileHit hit, bool surface = false, bool selfHit = false)
		{
			if (!PlayerHeadsetStatus.LocalViewAligned) return;
			if (!selfHit && hit.damage.playerID == SyncBus.LocalClientId)
				hitMarker.Show(hit.position, killed: false);
			if (!surface) hitEffects.Flash(hit.position);
			if (hit.direction == Vector3.zero) return;

			// Bot shots share the authority's bullet pool, but never its owner feedback.
			bool fromBot = hit.damage.playerID == ProjectileHit.BotId;
			ulong owner = fromBot && SyncBus.Active ? SyncBus.Current.OwnerClientId : hit.damage.playerID;
			bool local = owner == SyncBus.LocalClientId;
			flying.TryGetValue((owner, hit.shotId), out Bullet bullet);
			if (!local && bullet != null) bullet.StopAtHit(hit.position, surface);

			if (surface) return;
			// A late confirmation can outlive its pooled bullet. Fall back to the standard blaster.
			int prefabIndex = bullet != null ? bullet.PrefabIndex : 0;
			Color color = BulletVisuals.ShotColor(owner, fromBot);
			hitEffects.Burst(prefabIndex, hit.position, hit.direction, color, local && !fromBot);
		}

		public void ShowDeath(Vector3 point, ulong? killerId)
		{
			if (!PlayerHeadsetStatus.LocalViewAligned) return;
			bool localKill = killerId == SyncBus.LocalClientId;
			if (localKill) hitMarker.Show(point, killed: true);
			hitEffects.DeathBurst(point, localKill);
		}

		private void OnDisable() => hitMarker.Clear();

		private void LateUpdate()
		{
			if (!hitMarker.Active) return;
			Camera camera = MainXRRig.Camera;
			if (!camera || !SyncBus.Active || !PlayerHeadsetStatus.LocalViewAligned)
			{
				hitMarker.Clear();
				return;
			}
			hitMarker.Draw(camera);
		}

		public void Release(Bullet bullet)
		{
			(ulong, ushort) key = (bullet.OwnerClientId, bullet.ShotId);
			if (flying.TryGetValue(key, out Bullet current) && current == bullet)
				flying.Remove(key);

			pools[bullet.PrefabIndex].Release(bullet);
		}
	}
}
