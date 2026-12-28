using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
	/// <summary>Drives a pooled bullet's beam, light and single spark emitter.</summary>
	public class BulletVisuals : MonoBehaviour
	{
		private Bullet bullet = null;
		[SerializeField, Tooltip("Capsule drawn with the Laser shader. Only the middle stretches along Z.")]
		private MeshRenderer laserBody = null;
		[SerializeField, Min(0f), Tooltip("Maximum world-space length of the visible laser body.")]
		private float bodyLength = 1f;
		[SerializeField, Min(1f), Tooltip("A shot heard late is already partway down its path. Its tail starts at the muzzle and moves this many times faster than the head until the body is back to its normal length.")]
		private float lateTailSpeedMultiplier = 2f;
		[SerializeField, Min(0.001f), Tooltip("World-space radius the glow fades out by.")]
		private float glowRadius = 0.05f;
		[SerializeField, Tooltip("This bullet's own light, or the per-bullet template for its group's shared light.")]
		private Light pointLight = null;
		[SerializeField] private BulletGroupLight groupLightPrefab;
		[SerializeField] private ParticleSystem impactEffect = null;
		[SerializeField] private BulletSparkStyle surfaceSparks;
		[SerializeField] private BulletSparkStyle hitSparks;
		[SerializeField] private BulletSparkStyle deathSparks;
		[SerializeField] private Material overlayMaterial;
		[SerializeField, Min(0), Tooltip("Per pellet. Zero uses the full burst from the style.")]
		private int impactSparkLimit;
		[SerializeField, Min(0)] private float flashIntensity = 6f;
		[SerializeField, Min(0)] private float flashRange = 2.5f;

		private ParticleSystemRenderer sparkRenderer;
		private Material normalMaterial;
		private float flightIntensity;
		private float flightRange;
		private int flashFrame = -1;

		private static readonly int ColorID = Shader.PropertyToID("_Color");
		private MaterialPropertyBlock propertyBlock;
		private BulletGroupLight groupLight;

		private void Awake()
		{
			propertyBlock = new();

			sparkRenderer = impactEffect.GetComponent<ParticleSystemRenderer>();
			normalMaterial = sparkRenderer.sharedMaterial;
			flightIntensity = pointLight.intensity;
			flightRange = pointLight.range;
			laserBody.enabled = false;
			pointLight.enabled = false;
		}

		public void ResetVisuals()
		{
			LeaveGroupLight();
			laserBody.enabled = false;
			pointLight.enabled = false;
			flashFrame = -1;
			impactEffect.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
		}

		private void OnDestroy()
		{
			LeaveGroupLight();
		}

		private void LeaveGroupLight()
		{
			if (groupLight != null)
				groupLight.Leave(pointLight.transform);
			groupLight = null;
		}

		private Vector3 prevBulletPosition;
		private Vector3 shotDirection;
		// distance along the shot ray where the bullet hit; the body keeps
		// flying and drains into this point instead of vanishing on impact
		private float hitDistance = float.PositiveInfinity;
		private float localFireTime;

		public void Fire(Bullet bullet)
		{
			this.bullet = bullet;
			pointLight.intensity = flightIntensity;
			pointLight.range = flightRange;
			laserBody.enabled = true;
			hitDistance = float.PositiveInfinity;
			localFireTime = Time.time;

			prevBulletPosition = bullet.transform.position;
			shotDirection = bullet.Shot.ray.direction.normalized;
			if (shotDirection == Vector3.zero) shotDirection = bullet.transform.forward;
			pointLight.transform.position = prevBulletPosition;
			UpdateLaserBody(DistanceAlongShot(prevBulletPosition));

			Color color = ShotColor(bullet.OwnerClientId, bullet.Shot.fromBot);
			pointLight.color = color;
			Bullet.ShotData shot = bullet.Shot;
			pointLight.enabled = !shot.IsGrouped;
			if (shot.IsGrouped)
				groupLight = BulletGroupLight.Join(groupLightPrefab, bullet.OwnerClientId, shot.groupId, shot.groupSize, pointLight);

			propertyBlock.SetColor(ColorID, color);
			laserBody.SetPropertyBlock(propertyBlock);
		}

		private static Color ShotColor(ulong owner, bool fromBot)
		{
			byte team = 0;
			if (fromBot) team = MatchReferee.Instance.BotTeam;
			else if (PlayerAvatar.All.TryGetValue(owner, out PlayerAvatar shooter) && shooter != null)
				team = shooter.Team;
			return Teams.Colors[team == 0 ? Teams.Red : team];
		}

		public float Impact(bool surface, bool shooter)
		{
			Vector3 point = bullet.transform.position;
			hitDistance = DistanceAlongShot(point);
			Color teamColor = pointLight.color;
			LeaveGroupLight();
			pointLight.transform.position = point;
			pointLight.color = Color.white;
			// A close shotgun blast can land every pellet on the same spot.
			pointLight.intensity = bullet.Shot.IsGrouped ? flashIntensity / bullet.Shot.groupSize : flashIntensity;
			pointLight.range = flashRange;
			pointLight.enabled = true;
			flashFrame = Time.frameCount;

			bool overlay = !surface && shooter;
			SetSparks(point, surface ? bullet.transform.up : shotDirection, overlay);
			BulletSparkStyle style = surface ? surfaceSparks : hitSparks;
			return style.Play(impactEffect, sparkRenderer, overlay ? Color.white : teamColor, impactSparkLimit);
		}

		public float ShowDeath(Vector3 point, bool killer)
		{
			SetSparks(point, Vector3.up, killer);
			return deathSparks.Play(impactEffect, sparkRenderer, Color.white);
		}

		private void SetSparks(Vector3 point, Vector3 direction, bool overlay)
		{
			// The prefab's cone emits along local up.
			impactEffect.transform.SetPositionAndRotation(point, Quaternion.FromToRotation(Vector3.up, direction));
			sparkRenderer.sharedMaterial = overlay ? overlayMaterial : normalMaterial;
			sparkRenderer.allowOcclusionWhenDynamic = !overlay;
		}

		private void LateUpdate()
		{
			if (flashFrame >= 0 && flashFrame != Time.frameCount)
			{
				pointLight.enabled = false;
				flashFrame = -1;
			}
			if (!laserBody.enabled) return;

			Vector3 pos = bullet.transform.position;
			bool flying = float.IsPositiveInfinity(hitDistance);
			if (flying)
			{
				pointLight.transform.position = Vector3.Lerp(pos, prevBulletPosition, 0.5f);
				prevBulletPosition = pos;
			}

			// once stopped, the tip keeps the speed it would have had in flight
			float headDistance = flying
				? DistanceAlongShot(pos)
				: bullet.MetersPerSecond * bullet.Shot.GetFlightTime();
			UpdateLaserBody(headDistance);
		}

		private float DistanceAlongShot(Vector3 position)
		{
			return Mathf.Max(0f, Vector3.Dot(position - bullet.Shot.ray.origin, shotDirection));
		}

		private void UpdateLaserBody(float headDistance)
		{
			float lateTailDistance = bullet.MetersPerSecond * lateTailSpeedMultiplier * (Time.time - localFireTime);
			float tailDistance = Mathf.Max(0f, Mathf.Min(headDistance - bodyLength, lateTailDistance));

			if (tailDistance >= hitDistance)
			{
				laserBody.enabled = false;
				return;
			}

			headDistance = Mathf.Min(headDistance, hitDistance);
			float visibleBodyLength = headDistance - tailDistance;

			// Z includes both caps so Unity can cull the entire glow as the beam drains.
			Transform body = laserBody.transform;
			body.SetPositionAndRotation(
				bullet.Shot.ray.origin + shotDirection * ((headDistance + tailDistance) * 0.5f),
				bullet.FlightRotation);
			float diameter = glowRadius * 2f;
			body.localScale = new Vector3(diameter, diameter, visibleBodyLength + diameter);
		}
	}
}
