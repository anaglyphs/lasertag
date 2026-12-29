using System.Collections.Generic;
using System.Threading;
using Anaglyph.Audio;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using Anaglyph.LaserTag.Weapons.Explosions;
using Anaglyph.Netcode;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Grenades
{
	/// <summary>
	/// A launched grenade that bounces around and explodes when its fuse runs out, damaging every
	/// player and structure in range that the blast can reach. The owner simulates it and deals the
	/// damage; NetworkTransform carries it to everyone else and the explosion is one RPC.
	/// </summary>
	[RequireComponent(typeof(Rigidbody))]
	public class Grenade : NetworkBehaviour
	{
		[SerializeField, Min(0)] private float launchSpeed = 8f;
		[SerializeField, Min(0), Tooltip("Seconds from launch until it explodes.")]
		private float fuseSeconds = 2.5f;

		[SerializeField, Min(0.1f)] private float blastRadius = 2.5f;
		[SerializeField, Min(0), Tooltip("Damage at the center of the blast, falling to none at its edge.")]
		private float maxDamage = 110f;
		[SerializeField, Tooltip("What shields targets from the blast.")]
		private LayerMask blastBlockers = Physics.DefaultRaycastLayers;

		[SerializeField, Tooltip("Shown in the thrower's team colour.")]
		private Explosion explosionPrefab;

		[SerializeField] private AudioClip explodeSFX;
		[SerializeField] private int despawnDelay = 1;

		private static Collider[] blastOverlaps = new Collider[64];
		private static readonly Dictionary<Component, Vector3> nearestPointPerTarget = new();
		// scanned room chunks are no target, and near walls would crowd targets out of blastOverlaps
		private int blastTargets;

		private Rigidbody body;
		private NetworkTransform networkTransform;
		private Renderer[] renderers;
		private Collider[] colliders;
		private readonly List<Collider> ownerColliders = new();

		private bool launchPending;
		private Pose launchPose;
		private bool exploded;
		private float explodeTime;
		private CancellationTokenSource despawnCancelSrc;

		private void Awake()
		{
			body = GetComponent<Rigidbody>();
			networkTransform = GetComponent<NetworkTransform>();
			colliders = GetComponentsInChildren<Collider>(true);
			renderers = GetComponentsInChildren<Renderer>(true);
			blastTargets = Physics.DefaultRaycastLayers & ~ScanCover.Mask;
		}

		public override void OnNetworkSpawn()
		{
			exploded = false;
			SetBodyVisible(true);

			if (!IsOwner)
				return;

			explodeTime = Time.time + fuseSeconds;
			// NetworkRigidbody settles kinematic-ness during spawn, so the push waits a step.
			// A pooled grenade's body still holds where it last came to rest, and would put
			// the transform back there by then
			launchPose = new Pose(transform.position, transform.rotation);
			launchPending = true;
			IgnoreShooter();
		}

		public override void OnNetworkDespawn()
		{
			launchPending = false;
			despawnCancelSrc?.Cancel();
		}

		// launched from the hand, so it would otherwise bounce off its own shooter's head
		private void IgnoreShooter()
		{
			PlayerAvatar shooter = PlayerAvatar.Local;
			if (shooter == null)
				return;

			ownerColliders.Clear();
			shooter.GetComponentsInChildren(true, ownerColliders);
			foreach (Collider own in colliders)
			foreach (Collider other in ownerColliders)
				Physics.IgnoreCollision(own, other);
		}

		private void FixedUpdate()
		{
			if (!launchPending || body.isKinematic)
				return;

			launchPending = false;
			body.position = launchPose.position;
			body.rotation = launchPose.rotation;
			// teleport, so nobody watches it streak over from where it last landed
			networkTransform.Teleport(launchPose.position, launchPose.rotation, transform.localScale);
			body.linearVelocity = launchPose.forward * launchSpeed;
			body.angularVelocity = Vector3.zero;
		}

		private void Update()
		{
			if (IsSpawned && IsOwner && !exploded && Time.time >= explodeTime)
				ExplodeRpc(transform.position);
		}

		[Rpc(SendTo.Everyone, InvokePermission = RpcInvokePermission.Owner)]
		private void ExplodeRpc(Vector3 position)
		{
			exploded = true;
			SetBodyVisible(false);
			if (explosionPrefab != null)
				Explosion.Play(explosionPrefab, position, blastRadius, ThrowerTeamColor());
			if (explodeSFX != null)
				AudioPool.Play(explodeSFX, position);

			if (!IsOwner)
				return;

			body.linearVelocity = Vector3.zero;
			body.angularVelocity = Vector3.zero;
			DamageWithinBlast(position);
			DelayedDespawn().RunUntilCancelled();
		}

		private void DamageWithinBlast(Vector3 center)
		{
			nearestPointPerTarget.Clear();
			int count;
			while (true)
			{
				count = Physics.OverlapSphereNonAlloc(center, blastRadius, blastOverlaps,
					blastTargets, QueryTriggerInteraction.Ignore);
				if (count < blastOverlaps.Length) break;
				System.Array.Resize(ref blastOverlaps, blastOverlaps.Length * 2);
			}

			for (int i = 0; i < count; i++)
			{
				Collider hit = blastOverlaps[i];
				Component target = (Component)hit.GetComponentInParent<IProjectileDamageReceiver>()
					?? (Component)hit.GetComponentInParent<IDamageable>();
				if (target == null) continue;

				Vector3 point = hit.ClosestPoint(center);
				if (!IsReachable(center, point, target.transform)) continue;

				if (!nearestPointPerTarget.TryGetValue(target, out Vector3 nearest) ||
					(point - center).sqrMagnitude < (nearest - center).sqrMagnitude)
					nearestPointPerTarget[target] = point;
			}

			foreach ((Component target, Vector3 point) in nearestPointPerTarget)
			{
				float falloff = 1 - Vector3.Distance(center, point) / blastRadius;
				ProjectileHit.Deliver(target, new ProjectileHit
				{
					damage = new IDamageable.Data
					{
						playerID = OwnerClientId,
						damage = maxDamage * Mathf.Clamp01(falloff),
					},
					position = point,
				});
			}

			nearestPointPerTarget.Clear();
		}

		private bool IsReachable(Vector3 center, Vector3 point, Transform target)
		{
			if (Physics.Linecast(point, center, blastBlockers & ScanCover.Mask, QueryTriggerInteraction.Ignore))
				return false;
			if (!Physics.Linecast(center, point, out RaycastHit blocker, blastBlockers, QueryTriggerInteraction.Ignore))
				return true;

			Transform blocking = blocker.collider.transform;
			return blocking.IsChildOf(target) || blocking.IsChildOf(transform);
		}

		private void SetBodyVisible(bool visible)
		{
			foreach (Renderer r in renderers)
				r.enabled = visible;
		}

		// teamless throwers show red, as their lasers do
		private Color ThrowerTeamColor()
		{
			byte team = PlayerAvatar.All.TryGetValue(OwnerClientId, out PlayerAvatar thrower) && thrower != null
				? thrower.Team
				: (byte)0;
			return Teams.Colors[team == 0 ? Teams.Red : team];
		}

		private Awaitable DelayedDespawn()
		{
			despawnCancelSrc?.Dispose();
			despawnCancelSrc = new CancellationTokenSource();
			return NetworkObject.DespawnAfterSeconds(despawnDelay, despawnCancelSrc.Token);
		}
	}
}
