using Anaglyph.LaserTag.Weapons;
using UnityEngine;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Poses one blaster and exposes its actual grip and barrel for IK and firing.</summary>
	public sealed class BotBlaster
	{
		private readonly Transform gun;
		private Vector3 reach;
		private float extension, gripSide = 1;

		public WeaponVisual Visual { get; }
		public Vector3 Forward => gun.forward;
		public Vector3 Trigger => Visual.Handle.position - gun.forward * 0.055f;
		public float GripSide => gripSide;
		public bool Raised => reach != Vector3.zero;
		public Vector3 WeaponPivot => gun.position + gun.up * 0.057f - gun.forward * extension;
		public Vector3 Muzzle => gun.TransformPoint(0, 0.057f, BarrelLength);

		private const float BarrelLength = 0.134f;

		public BotBlaster(WeaponVisual visual)
		{
			Visual = visual;
			gun = visual.transform;
		}

		public void Aim(Vector3 shoulder, Vector3 desiredReach, Vector3 target, Quaternion facing, int hand)
		{
			reach = Vector3.MoveTowards(reach, desiredReach, 2.1f * Time.deltaTime);
			Vector3 pivot = shoulder + reach;
			Vector3 direction = target - pivot;
			Quaternion rotation = facing * Quaternion.Euler(28, 0, 0);
			if (Raised && direction.sqrMagnitude > 0.01f)
			{
				Vector3 horizontal = Vector3.ProjectOnPlane(direction, Vector3.up);
				float pitch = -Mathf.Atan2(direction.y, horizontal.magnitude) * Mathf.Rad2Deg;
				float yaw = Vector3.SignedAngle(facing * Vector3.forward, horizontal, Vector3.up);
				rotation = facing * Quaternion.Euler(pitch, Mathf.Clamp(yaw, -55, 55), 0);
			}

			float side = Vector3.Dot(reach, rotation * Vector3.right);
			if (hand != 0) gripSide = hand;
			else if (Mathf.Abs(side) > 0.04f)
				gripSide = Mathf.MoveTowards(gripSide, Mathf.Sign(side), 12 * Time.deltaTime);
			float tucked = 1 - Mathf.Clamp01(reach.magnitude / 0.15f);
			pivot += facing * new Vector3((hand == 0 ? 0.12f : 0.17f) * gripSide, -0.09f, 0) * tucked;
			rotation *= Quaternion.Euler(0, 0, -side * (hand == 0 ? 45 : 20));
			rotation = Quaternion.RotateTowards(gun.rotation, rotation, 420 * Time.deltaTime);
			float desired = Raised ? Mathf.Lerp(0.34f, 0.43f, Mathf.Abs(side) / 0.23f) : 0.22f;
			if (Raised) desired = Mathf.Clamp(direction.magnitude - BarrelLength - 0.2f, 0.08f, desired);
			extension = Mathf.MoveTowards(extension, desired, 1.6f * Time.deltaTime);
			gun.SetPositionAndRotation(pivot + rotation * new Vector3(0, -0.057f, extension), rotation);
		}
	}
}
