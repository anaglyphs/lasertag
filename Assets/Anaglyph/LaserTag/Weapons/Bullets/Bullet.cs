using System;
using System.Runtime.InteropServices;
using Anaglyph.Audio;
using Anaglyph.Debugging;
using Anaglyph.LaserTag.Player;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using UnityEngine;
using UnityEngine.Serialization;
using Utilities.XR;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>
	/// A local bullet from the <see cref="BulletPool"/>. Every headset flies its own copy along the shot's ray
	/// and shows where it lands; only the shooter's copy deals damage.
	/// </summary>
	public class Bullet : MonoBehaviour
	{
		private const float MaxTravelDist = 100;
		private static float SharedTime => SharedNetworkTime.TimeAsFloat;

		[SerializeField] private float metersPerSecond;
		[SerializeField, Min(0)] private float collisionRadius;
		[SerializeField] private AnimationCurve damageOverDistance = AnimationCurve.Constant(0, MaxTravelDist, 50f);

		[FormerlySerializedAs("despawnDelay")]
		[SerializeField, Min(0), Tooltip("Lets the impact effect finish before the bullet returns to the pool.")]
		private float secondsShownAfterImpact = 1;

		[SerializeField] private AudioClip collideSFX;
		[SerializeField, Min(0.01f)] private float collideSFXFullVolumeDistance = 1;

		[Serializable, StructLayout(LayoutKind.Sequential)]
		public struct ShotData
		{
			public Ray ray;
			public float serverTimeShot;
			public ushort groupId;
			public ushort groupSize;
			public bool hitsShooter;
			public bool fromBot;

			public bool IsGrouped => groupSize > 1;

			public float GetFlightTime()
			{
				return SharedTime - serverTimeShot;
			}
		}

		public ShotData Shot { get; private set; }
		public ulong OwnerClientId { get; private set; }
		public ushort ShotId { get; private set; }
		public float MetersPerSecond => metersPerSecond;
		internal int PrefabIndex { get; set; }
		internal Quaternion FlightRotation { get; private set; }

		private bool isAlive;
		private bool hasCollided;
		private bool firstCast;
		private Transform firingBot;
		private RaycastHit[] castHits = new RaycastHit[8];
		private static int frameCollidersWereSynced = -1;

		public event Action OnFire = delegate { };
		public event Action<bool> OnCollide = delegate { };
		public event Action OnReleased = delegate { };

		private bool IsShooters => OwnerClientId == SyncBus.LocalClientId;

		internal void Launch(ulong owner, ushort shotId, ShotData shot, Transform firingBot)
		{
			this.firingBot = firingBot;
			OwnerClientId = owner;
			ShotId = shotId;
			Shot = shot;
			isAlive = true;
			hasCollided = false;
			firstCast = true;

			// start at the muzzle so the first Update casts the whole path flown before this headset heard of the shot
			FlightRotation = Quaternion.LookRotation(shot.ray.direction);
			transform.SetPositionAndRotation(shot.ray.origin, FlightRotation);
			PlayerMasks.Recording?.Launch(this, collisionRadius);
			OnFire.Invoke();
		}

		private void Update()
		{
			if (AnaglyphDebugging.DebugMode) DrawDebug();

			if (!isAlive) return;

			Vector3 prevPos = transform.position;
			float travelDist = metersPerSecond * Shot.GetFlightTime();
			Vector3 position = Shot.ray.GetPoint(travelDist);
			transform.SetPositionAndRotation(position, FlightRotation);

			if (TryCastAlongFlight(prevPos, position, out RaycastHit physHit, out Component target))
			{
				IProjectileDamageReceiver receiver = target.GetComponentInParent<IProjectileDamageReceiver>();
				bool surface = receiver == null || receiver.UseSurfaceImpact;
				if (IsShooters && (receiver != null || target.GetComponentInParent<IDamageable>() != null))
					ApplyHit(physHit, target);
				Collide(physHit.point, physHit.normal, surface);
				return;
			}

			if (travelDist > MaxTravelDist && (!Shot.fromBot || !HasPlayerAhead()))
				Release();
		}

		private bool HasPlayerAhead()
		{
			Vector3 position = transform.position;
			Vector3 direction = Shot.ray.direction;
			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
				if (player.CanInteract && Vector3.Dot(player.HeadCenter - position, direction) >= 0)
					return true;
			return false;
		}

		// physics otherwise sees moved colliders only after a fixed step
		private static void SyncCollidersOncePerFrame()
		{
			if (frameCollidersWereSynced == Time.frameCount) return;

			using AndroidTrace trace = new("Bullet.SyncTransforms");
			frameCollidersWereSynced = Time.frameCount;
			Physics.SyncTransforms();
		}

		private bool TryCastAlongFlight(Vector3 from, Vector3 to, out RaycastHit nearestHit, out Component target)
		{
			target = null;
			nearestHit = default;
			Vector3 travel = to - from;
			float distance = travel.magnitude;
			if (distance <= 0) return false;
			SyncCollidersOncePerFrame();
			using AndroidTrace trace = new("Bullet.Cast");
			Transform shooter = !Shot.hitsShooter && PlayerAvatar.All.TryGetValue(OwnerClientId, out PlayerAvatar avatar) && avatar != null
				? avatar.transform
				: firingBot;
			// A turret or bot can see a different side of cover from the headset.
			PlayerMasks masks = IsShooters && !Shot.fromBot && !Shot.hitsShooter ? PlayerMasks.Instance : null;
			if (masks && masks.isActiveAndEnabled)
			{
				bool active = masks.PrepareHits();
				if (firstCast && AnaglyphDebugging.DebugMode)
				{
					// Compare the whole aim ray at one instant. A collider and its plane often lie in different flight steps.
					if (active) Trace(Shot.ray, MaxTravelDist, shooter, masks, true, out _, out _);
					else masks.CountFallbackRay();
				}
				if (!active) masks = null;
			}
			else masks = null;
			firstCast = false;
			return Trace(new Ray(from, travel / distance), distance, shooter, masks, false, out nearestHit, out target);
		}

		private bool Trace(Ray ray, float distance, Transform shooter, PlayerMasks masks, bool compare,
			out RaycastHit nearestHit, out Component target)
		{
			nearestHit = default;
			int hitCount;
			while (true)
			{
				hitCount = collisionRadius > 0
					? Physics.SphereCastNonAlloc(ray, collisionRadius, castHits, distance,
						Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
					: Physics.RaycastNonAlloc(ray, castHits, distance,
						Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
				if (hitCount < castHits.Length) break;
				// A full, unsorted cast can omit the nearest body part or an intervening wall.
				Array.Resize(ref castHits, castHits.Length * 2);
			}

			Collider ordinary = null;
			float ordinaryDistance = float.PositiveInfinity;
			target = null;
			bool found = false;
			for (int i = 0; i < hitCount; i++)
			{
				RaycastHit hit = castHits[i];
				if (found && hit.distance >= nearestHit.distance) continue;
				Collider collider = hit.collider;
				// a remote shooter's avatar lags behind their real body, so their own shot can cross it
				if (shooter != null && collider.transform.IsChildOf(shooter)) continue;
				if (compare && hit.distance < ordinaryDistance)
				{
					ordinaryDistance = hit.distance;
					ordinary = collider;
				}
				if (masks && masks.Replaces(collider)) continue;
				// sweeps that start overlapping report a zero point; keep the bullet on its path instead
				if (hit.distance <= 0) hit.point = ray.origin;
				nearestHit = hit;
				target = collider;
				found = true;
			}
			float limit = found ? nearestHit.distance : distance;
			if (masks)
			{
				PlayerAvatar player = masks.Cast(ray, limit, collisionRadius, out RaycastHit maskHit);
				if (player && (!found || maskHit.distance < nearestHit.distance))
				{
					target = player;
					nearestHit = maskHit;
					found = true;
				}
				if (compare) masks.CompareRay(ordinary, target);
			}
			if (!compare) PlayerMasks.Recording?.Segment(this, ray, distance, limit, masks != null, target, nearestHit);
			return found;
		}

		private void ApplyHit(RaycastHit physHit, Component target)
		{
			float dist = Vector3.Distance(Shot.ray.origin, physHit.point);
			if (Shot.fromBot && target.GetComponentInParent<PlayerAvatar>() == null) return;
			float hitDamage = Shot.fromBot ? 16 : damageOverDistance.Evaluate(dist);
			if (target.TryGetComponent(out BulletDamageMultiplier region)) hitDamage *= region.multiplier;

			ProjectileHit.Deliver(target, new ProjectileHit
			{
				damage = new IDamageable.Data
				{
					playerID = Shot.fromBot ? ProjectileHit.BotId : OwnerClientId,
					damage = hitDamage
				},
				position = physHit.point,
				direction = Shot.ray.direction,
				shotId = ShotId
			});
		}

		internal void StopAtHit(Vector3 point, bool surface)
		{
			if (!hasCollided) Collide(point, -Shot.ray.direction, surface);
		}

		private void DrawDebug()
		{
			Color color = isAlive ? Color.white : Color.yellow;

			XRGizmos.DrawWireSphere(transform.position, transform.rotation, 0.1f, color);
			XRGizmos.DrawArrow(transform.position, transform.rotation, color);
		}

		private void Collide(Vector3 pos, Vector3 norm, bool surface)
		{
			PlayerMasks.Recording?.EndShot(this, pos, true);
			hasCollided = true;
			isAlive = false;
			transform.position = pos;
			transform.up = norm;

			OnCollide.Invoke(surface);
			AudioPool.Play(collideSFX, transform.position, 1, collideSFXFullVolumeDistance);
			ReleaseAfterImpact().RunUntilCancelled();
		}

		private async Awaitable ReleaseAfterImpact()
		{
			await Awaitable.WaitForSecondsAsync(secondsShownAfterImpact, destroyCancellationToken);
			Release();
		}

		private void Release()
		{
			if (!hasCollided) PlayerMasks.Recording?.EndShot(this, transform.position, false);
			isAlive = false;
			OnReleased.Invoke();
			BulletPool.Instance.Release(this);
		}
	}
}
