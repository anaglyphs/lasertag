using Anaglyph.Audio;
using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.Netcode;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;

namespace Anaglyph.LaserTag.Weapons.Placers
{
	/// <summary>
	/// Builds itself over a few seconds once placed, then turns its head toward the nearest enemy it
	/// can see and fires at it. The head hangs on a spring and drifts slightly, so it takes a moment
	/// to settle and misses more often the farther away its target is. A faint laser shows where the
	/// head points. The placer's headset picks targets and fires; every peer swings the head itself.
	/// </summary>
	[RequireComponent(typeof(Structure))]
	public class Turret : NetworkBehaviour
	{
		private const ulong NoTarget = ulong.MaxValue;
		private const float SecondsBetweenTargetSearches = 0.25f;

		[Tooltip("Turns freely on top of the fixed base; its forward is the aim.")]
		[SerializeField] private Transform head;
		[SerializeField] private Transform muzzle;
		[Tooltip("A bullet prefab listed in the BulletPool.")]
		[SerializeField] private GameObject boltPrefab;
		[SerializeField] private LineRenderer laserSight;

		[SerializeField, Min(0)] private float buildSeconds = 5;
		[Tooltip("How hard the head pulls toward its aim. Higher settles faster.")]
		[SerializeField, Min(0.1f)] private float aimStiffness = 40;
		[Tooltip("How quickly the head's swing dies down. Lower wobbles longer.")]
		[SerializeField, Min(0)] private float aimDamping = 6;
		[Tooltip("How far the aim drifts while held still, so far targets are missed more often.")]
		[SerializeField, Min(0)] private float aimDriftDegrees = 1.5f;
		[SerializeField, Min(0)] private float aimDriftPerSecond = 1.2f;
		[Tooltip("Only how far the laser sight is drawn; targets are seen at any distance.")]
		[SerializeField, Min(0.1f)] private float laserLength = 30;
		[SerializeField, Range(0, 89)] private float maxPitchDown = 35;
		[SerializeField, Range(0, 89)] private float maxPitchUp = 70;
		[SerializeField, Min(0.05f)] private float secondsBetweenShots = 0.4f;
		[Tooltip("Fires once the head points this close to the target.")]
		[SerializeField, Range(0, 30)] private float fireWithinDegrees = 4;
		[Tooltip("Aims this far below a target's head, at the torso.")]
		[SerializeField] private float aimBelowHead = 0.3f;
		[Tooltip("What blocks the turret's view and its laser sight.")]
		[SerializeField] private LayerMask sightBlockers;

		[SerializeField] private AudioClip fireSound;
		[SerializeField, Min(0.01f)] private float fireSoundFullVolumeDistance = 4;

		[SerializeField] private UnityEvent onBuilt = new();
		[SerializeField] private UnityEvent onFire = new();

		private readonly NetworkVariable<float> buildStartSync = new();
		private readonly NetworkVariable<ulong> targetSync = new(NoTarget);

		private Structure structure;
		private Vector3 fullHeadScale;
		private bool built;
		private float yaw, pitch, yawVelocity, pitchVelocity;
		private float aimYaw, aimPitch;
		private float nextTargetSearch;
		private float nextShot;
		private RaycastHit[] sightHits = new RaycastHit[16];

		private float BuildProgress => buildSeconds <= 0 ? 1 :
			Mathf.Clamp01((SharedNetworkTime.TimeAsFloat - buildStartSync.Value) / buildSeconds);

		private BulletPool bulletPool;

		private void Start()
		{
			bulletPool = BulletPool.Instance;
		}

		private void Awake()
		{
			TryGetComponent(out structure);
			fullHeadScale = head.localScale;
			laserSight.useWorldSpace = true;
			laserSight.positionCount = 2;
		}

		// pooled instances are reused, so every spawn starts from scratch
		public override void OnNetworkSpawn()
		{
			if (IsOwner)
			{
				buildStartSync.Value = SharedNetworkTime.TimeAsFloat;
				targetSync.Value = NoTarget;
			}

			built = false;
			nextShot = 0;
			yaw = aimYaw = transform.eulerAngles.y;
			pitch = aimPitch = yawVelocity = pitchVelocity = 0;
			head.rotation = Quaternion.Euler(pitch, yaw, 0);
			ShowBuildProgress(0);
		}

		private void Update()
		{
			if (!IsSpawned) return;

			if (!built)
			{
				float progress = BuildProgress;
				ShowBuildProgress(progress);
				if (progress < 1) return;
				built = true;
				onBuilt.Invoke();
			}

			if (IsOwner && Time.time >= nextTargetSearch)
			{
				nextTargetSearch = Time.time + SecondsBetweenTargetSearches;
				ulong nearest = FindTarget();
				if (targetSync.Value != nearest) targetSync.Value = nearest;
			}

			bool hasTarget = TryGetAimPoint(out Vector3 aimPoint);
			if (hasTarget) AimAt(aimPoint);
			SwingHead();
			UpdateLaserSight();

			if (IsOwner && hasTarget && IsPointingAt(aimPoint)) TryFire();
		}

		private void ShowBuildProgress(float progress)
		{
			head.localScale = fullHeadScale * Mathf.Max(0.05f, progress);
			laserSight.enabled = progress >= 1;
		}

		private bool TryGetAimPoint(out Vector3 aimPoint)
		{
			aimPoint = default;
			if (!PlayerAvatar.All.TryGetValue(targetSync.Value, out PlayerAvatar target) || target == null) return false;
			aimPoint = AimPointOn(target);
			return true;
		}

		private Vector3 AimPointOn(PlayerAvatar player) =>
			player.HeadTransform.position + Vector3.down * aimBelowHead;

		private ulong FindTarget()
		{
			ulong nearest = NoTarget;
			float nearestDistance = float.PositiveInfinity;

			foreach (PlayerAvatar player in PlayerAvatar.All.Values)
			{
				if (!IsEnemy(player)) continue;
				Vector3 aimPoint = AimPointOn(player);
				float distance = Vector3.Distance(head.position, aimPoint);
				if (distance > nearestDistance || !CanTiltTo(aimPoint) || !CanSee(player, aimPoint)) continue;
				nearest = player.OwnerClientId;
				nearestDistance = distance;
			}

			return nearest;
		}

		private bool IsEnemy(PlayerAvatar player)
		{
			if (player == null || !player.CanInteract || structure.IsFriendlyTo(player.OwnerClientId)) return false;
			// players without a team during a team match are onlookers
			return structure.Team == 0 || player.Team != 0;
		}

		// a target too steeply above or below can never be fired at, and would keep the others from being chosen
		private bool CanTiltTo(Vector3 aimPoint)
		{
			float pitchDown = -Mathf.Asin((aimPoint - head.position).normalized.y) * Mathf.Rad2Deg;
			return pitchDown >= -maxPitchUp - fireWithinDegrees && pitchDown <= maxPitchDown + fireWithinDegrees;
		}

		private bool CanSee(PlayerAvatar player, Vector3 aimPoint)
		{
			Vector3 toTarget = aimPoint - head.position;
			if (!TryCastSight(head.position, toTarget.normalized, toTarget.magnitude, out RaycastHit blocker))
				return true;
			return blocker.collider.transform.IsChildOf(player.transform);
		}

		private void AimAt(Vector3 aimPoint)
		{
			Vector3 direction = aimPoint - head.position;
			if (direction.sqrMagnitude < 1e-6f) return;
			direction.Normalize();

			// positive pitch looks down
			aimPitch = Mathf.Clamp(-Mathf.Asin(direction.y) * Mathf.Rad2Deg, -maxPitchUp, maxPitchDown);
			aimYaw = Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
		}

		private void SwingHead()
		{
			// shared time and a per-turret seed keep every peer's drift alike
			float time = SharedNetworkTime.TimeAsFloat * aimDriftPerSecond;
			float seed = NetworkObjectId * 7.31f;
			float targetYaw = aimYaw + Drift(seed, time);
			float targetPitch = aimPitch + Drift(seed + 3.7f, time);

			// small steps keep a stiff spring stable through long frames
			const float maxStep = 0.01f;
			float remaining = Time.deltaTime;
			while (remaining > 0)
			{
				float dt = Mathf.Min(maxStep, remaining);
				remaining -= dt;
				yawVelocity += (aimStiffness * Mathf.DeltaAngle(yaw, targetYaw) - aimDamping * yawVelocity) * dt;
				pitchVelocity += (aimStiffness * (targetPitch - pitch) - aimDamping * pitchVelocity) * dt;
				yaw += yawVelocity * dt;
				pitch += pitchVelocity * dt;
			}

			yaw = Mathf.Repeat(yaw, 360);
			head.rotation = Quaternion.Euler(pitch, yaw, 0);
		}

		private float Drift(float seed, float time) => (Mathf.PerlinNoise(seed, time) * 2 - 1) * aimDriftDegrees;

		private bool IsPointingAt(Vector3 aimPoint) =>
			Vector3.Angle(muzzle.forward, aimPoint - muzzle.position) <= fireWithinDegrees;

		private void TryFire()
		{
			if (Time.time < nextShot || !MatchReferee.WeaponsAreLive) return;
			nextShot = Time.time + secondsBetweenShots;

			// its placer may have switched to the other team
			bulletPool.Fire(boltPrefab, new Ray(muzzle.position, muzzle.forward), hitsShooter: true);
			FireRpc();
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void FireRpc()
		{
			AudioPool.Play(fireSound, muzzle.position, 1, fireSoundFullVolumeDistance);
			onFire.Invoke();
		}

		private void UpdateLaserSight()
		{
			Vector3 start = muzzle.position;
			Vector3 end = TryCastSight(start, muzzle.forward, laserLength, out RaycastHit hit)
				? hit.point
				: start + muzzle.forward * laserLength;
			laserSight.SetPosition(0, start);
			laserSight.SetPosition(1, end);
		}

		/// <summary>The nearest hit that isn't part of this turret.</summary>
		private bool TryCastSight(Vector3 origin, Vector3 direction, float distance, out RaycastHit nearest)
		{
			nearest = default;
			Ray ray = new(origin, direction);
			int count;
			while (true)
			{
				count = Physics.RaycastNonAlloc(ray, sightHits, distance, sightBlockers, QueryTriggerInteraction.Ignore);
				if (count < sightHits.Length) break;
				System.Array.Resize(ref sightHits, sightHits.Length * 2);
			}

			bool found = false;
			for (int i = 0; i < count; i++)
			{
				RaycastHit hit = sightHits[i];
				if (hit.collider.transform.IsChildOf(transform)) continue;
				if (found && hit.distance >= nearest.distance) continue;
				nearest = hit;
				found = true;
			}

			if (!ScanCover.TryBackface(ray, found ? nearest.distance : distance, sightBlockers, out RaycastHit backface))
				return found;
			nearest = backface;
			return true;
		}
	}
}
