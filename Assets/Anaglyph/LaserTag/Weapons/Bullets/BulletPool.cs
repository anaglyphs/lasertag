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
	[DefaultExecutionOrder(200)] // resolves lights after both individual and grouped shots have moved
	public class BulletPool : MonoBehaviour
	{
		public static BulletPool Instance { get; private set; }
		public event Action<ulong, Bullet.ShotData> ShotLaunched = delegate { };

		[Tooltip("Every bullet a weapon may fire. Shots name their bullet by its place in this list, so it must match on every headset.")]
		[SerializeField] private Bullet[] prefabs = Array.Empty<Bullet>();
		[SerializeField, Min(0)] private int prewarmPerPrefab = 20;
		[SerializeField, Range(0, 16), Tooltip("Maximum simultaneous point lights for flying shots and impacts.")]
		private int maxShotLights = 6;
		[SerializeField] private HitMarker hitMarker = new();
		internal ShotLights Lights { get; private set; }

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
			Lights = new ShotLights(maxShotLights);

			pools = new ObjectPool<Bullet>[prefabs.Length];
			for (int i = 0; i < prefabs.Length; i++)
				pools[i] = CreatePool(i);

			shotEvent.Register();
		}

		private void Start() => Subscribe();

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			shotEvent.Received += OnShotReceived;
			SyncBus.Deactivated += ClearShots;
		}

		private void OnDestroy()
		{
			shotEvent.Unregister();
			if (Instance == this) Instance = null;
		}

		private ObjectPool<Bullet> CreatePool(int prefabIndex)
		{
			Bullet prefab = prefabs[prefabIndex];
			int prewarm = prefab.CreateOnDemand ? 0 : prewarmPerPrefab;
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
				defaultCapacity: prewarm);

			if (prewarm == 0) return pool;
			Bullet[] prewarmed = new Bullet[prewarm];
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
			if (SyncBus.MayHaveRemotePeers) shotEvent.Raise(message);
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
			FindBullet(hit)?.StopAtHit(hit.position, surface);
		}

		private Bullet FindBullet(ProjectileHit hit)
		{
			if (hit.direction == Vector3.zero) return null;

			// Bots share the authority's shot IDs, but never its owner feedback.
			bool fromBot = hit.damage.playerID == ProjectileHit.BotId;
			ulong owner = fromBot && SyncBus.Active ? SyncBus.Current.OwnerClientId : hit.damage.playerID;
			flying.TryGetValue((owner, hit.shotId), out Bullet bullet);
			return bullet;
		}

		public void ShowDeath(ProjectileHit hit, bool selfHit = false)
		{
			if (!PlayerHeadsetStatus.LocalViewAligned) return;
			bool localKill = !selfHit && hit.damage.playerID == SyncBus.LocalClientId;
			if (localKill) hitMarker.Show(hit.position, killed: true);

			// Area damage and late confirmations have no live shot. Borrow just the standard bullet's visuals.
			Bullet bullet = FindBullet(hit) ?? pools[0].Get();
			bullet.ShowDeath(hit.position, localKill);
		}

		private void OnDisable()
		{
			if (!didStart) return;
			shotEvent.Received -= OnShotReceived;
			SyncBus.Deactivated -= ClearShots;
			ClearShots();
		}

		private void ClearShots()
		{
			hitMarker.Clear();
			Lights.Clear();
			// Death effects may have borrowed a bullet without a shot ID.
			for (int i = 0; i < transform.childCount; i++)
			{
				Transform child = transform.GetChild(i);
				if (child.gameObject.activeSelf && child.TryGetComponent(out Bullet bullet))
					bullet.Release();
			}
			flying.Clear();
		}

		private void LateUpdate()
		{
			Lights.Apply();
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
