using System;
using System.Collections.Generic;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using UnityEngine;
using UnityEngine.Pool;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>
	/// Fires bullets as local pooled objects. A shot reaches the other headsets as one small message and
	/// each flies its own copy. Only the shooter's headset deals damage, and it sends a second message only
	/// when a shot hits something that can take damage, so every headset shows that impact in the same place.
	/// </summary>
	public class BulletPool : MonoBehaviour
	{
		public static BulletPool Instance { get; private set; }
		public event Action<ulong, Bullet.ShotData> ShotLaunched = delegate { };

		[Tooltip("Every bullet a weapon may fire. Shots name their bullet by its place in this list, so it must match on every headset.")]
		[SerializeField] private Bullet[] prefabs = Array.Empty<Bullet>();
		[SerializeField, Min(0)] private int prewarmPerPrefab = 20;

		private struct ShotMessage
		{
			public Bullet.ShotData shot;
			public ushort shotId;
			public byte prefabIndex;
		}

		private struct HitMessage
		{
			public Vector3 point;
			public Vector3 normal;
			public ushort shotId;
		}

		private static readonly SyncEvent<ShotMessage> shotEvent = new("bullets.shot", EventRoute.Direct);
		private static readonly SyncEvent<HitMessage> hitEvent = new("bullets.hit", EventRoute.Direct);

		private ObjectPool<Bullet>[] pools;
		private readonly Dictionary<(ulong owner, ushort shotId), Bullet> flying = new();
		private ushort nextShotId;

		private void Awake()
		{
			Instance = this;

			pools = new ObjectPool<Bullet>[prefabs.Length];
			for (int i = 0; i < prefabs.Length; i++)
				pools[i] = CreatePool(i);

			shotEvent.Register();
			hitEvent.Register();
			shotEvent.Received += OnShotReceived;
			hitEvent.Received += OnHitReceived;
		}

		private void OnDestroy()
		{
			shotEvent.Received -= OnShotReceived;
			hitEvent.Received -= OnHitReceived;
			shotEvent.Unregister();
			hitEvent.Unregister();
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

		/// <summary>Called by the shooter's own bullet when it hits something that can take damage.</summary>
		public void SendHit(ushort shotId, Vector3 point, Vector3 normal) =>
			hitEvent.Raise(new HitMessage { point = point, normal = normal, shotId = shotId });

		private void OnHitReceived(ulong sender, HitMessage message)
		{
			if (sender == SyncBus.LocalClientId) return;
			if (flying.TryGetValue((sender, message.shotId), out Bullet bullet))
				bullet.ShowHitFromShooter(message.point, message.normal);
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
