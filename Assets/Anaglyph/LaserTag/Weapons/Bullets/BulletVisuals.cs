using Anaglyph.LaserTag.Matches;
using Anaglyph.LaserTag.Player;
using Anaglyph.LaserTag.Player.Teams;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons.Bullets
{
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
		public ParticleSystem ImpactEffect => impactEffect;

		private static readonly int ColorID = Shader.PropertyToID("_Color");
		private MaterialPropertyBlock propertyBlock;
		private BulletGroupLight groupLight;

		private void Awake()
		{
			propertyBlock = new();

			bullet = GetComponentInParent<Bullet>();
			laserBody.enabled = false;

			bullet.OnFire += HandleFire;
			bullet.OnCollide += HandleCollision;
			bullet.OnReleased += LeaveGroupLight;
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

		private void HandleFire()
		{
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

			ParticleSystem.MainModule partMod = impactEffect.main;
			partMod.startColor = color;
		}

		internal static Color ShotColor(ulong owner, bool fromBot)
		{
			byte team = 0;
			if (fromBot) team = MatchReferee.Instance.BotTeam;
			else if (PlayerAvatar.All.TryGetValue(owner, out PlayerAvatar shooter) && shooter != null)
				team = shooter.Team;
			return Teams.Colors[team == 0 ? Teams.Red : team];
		}

		private void HandleCollision(bool surface) => ShowImpact(surface).RunUntilCancelled();

		private async Awaitable ShowImpact(bool surface)
		{
			// the bullet already sits on the hit point
			hitDistance = DistanceAlongShot(bullet.transform.position);
			if (surface)
			{
				impactEffect.Play();
				await Awaitable.NextFrameAsync(destroyCancellationToken);
			}
			pointLight.enabled = false;
			LeaveGroupLight();
		}

		private void LateUpdate()
		{
			if (!laserBody.enabled) return;

			Vector3 pos = bullet.transform.position;
			Vector3 prevPos = prevBulletPosition;
			pointLight.transform.position = Vector3.Lerp(pos, prevPos, 0.5f);
			prevBulletPosition = pos;

			// once stopped, the tip keeps the speed it would have had in flight
			float headDistance = float.IsPositiveInfinity(hitDistance)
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
