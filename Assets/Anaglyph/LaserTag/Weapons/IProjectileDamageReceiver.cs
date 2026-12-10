using Unity.Netcode;
using UnityEngine;

namespace Anaglyph.LaserTag.Weapons
{
	public struct ProjectileHit : INetworkSerializeByMemcpy
	{
		public IDamageable.Data damage;
		public Vector3 position;

		/// <summary>Damages whatever <paramref name="hit"/> belongs to, on the client dealing the damage.</summary>
		public static void Deliver(Component hit, ProjectileHit projectileHit)
		{
			IProjectileDamageReceiver receiver = hit.GetComponentInParent<IProjectileDamageReceiver>();
			if (receiver != null)
				receiver.ReceiveProjectileHit(projectileHit);
			else
				IDamageable.DamageParentOf(hit, projectileHit.position, projectileHit.damage);
		}
	}

	public interface IProjectileDamageReceiver
	{
		void ReceiveProjectileHit(ProjectileHit hit);
	}
}
