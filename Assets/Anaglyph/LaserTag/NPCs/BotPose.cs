using Anaglyph.LaserTag.Weapons;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace Anaglyph.LaserTag.NPCs
{
	/// <summary>Drives the Humanoid rig from replicated movement, with both hands on the gun.</summary>
	[RequireComponent(typeof(Animator))]
	public sealed class BotPose : MonoBehaviour
	{
		public float Depth { get; set; }
		public float Speed { get; private set; }
		private float Crouch => Mathf.Clamp01(Depth / BotCover.ClipDrop);
		private float CrouchStride => Mathf.Lerp(1.4f, 0.42f, Mathf.InverseLerp(BotCover.ClipDrop, BotCover.Duck, Depth));
		public Vector3 Eyes => (leftEye.position + rightEye.position) * 0.5f;
		public Vector3 LeftShoulder => leftShoulder.position;
		public Vector3 RightShoulder => rightShoulder.position;
		public Vector3 WeaponPivot => gun.position + gun.up * 0.057f - gun.forward * extension;

		private Animator animator;
		private Transform leftEye, rightEye, leftShoulder, rightShoulder;
		private Transform grip, gun;
		private float extension, gripSide = 1;
		private PlayableGraph graph;
		private AnimationMixerPlayable mixer;
		private AnimationClipPlayable idle, walk, run, crouch;
		private Vector3 previousPosition, strideDirection;
		private float acceleration, stride, gaitYaw;

		public void Initialize(WeaponVisual weapon, float acceleration)
		{
			this.acceleration = acceleration;
			grip = weapon.Handle;
			gun = weapon.transform;
		}

		public void AimWeapon(Vector3 shoulder, Vector3 reach, Vector3 target, Quaternion facing)
		{
			bool ready = reach != Vector3.zero;
			Vector3 pivot = shoulder + reach;
			Vector3 direction = target - pivot;
			Quaternion rotation = facing * Quaternion.Euler(28, 0, 0);
			if (ready && direction.sqrMagnitude > 0.01f)
			{
				Vector3 horizontal = Vector3.ProjectOnPlane(direction, Vector3.up);
				float pitch = -Mathf.Atan2(direction.y, horizontal.magnitude) * Mathf.Rad2Deg;
				float yaw = Vector3.SignedAngle(facing * Vector3.forward, horizontal, Vector3.up);
				rotation = facing * Quaternion.Euler(pitch, Mathf.Clamp(yaw, -55, 55), 0);
			}

			float side = Vector3.Dot(reach, rotation * Vector3.right);
			if (Mathf.Abs(side) > 0.04f)
				gripSide = Mathf.MoveTowards(gripSide, Mathf.Sign(side), 12 * Time.deltaTime);
			float tucked = 1 - Mathf.Clamp01(reach.magnitude / 0.15f);
			pivot += facing * new Vector3(0.12f * gripSide, -0.09f, 0) * tucked;
			rotation *= Quaternion.Euler(0, 0, -side * 45);
			rotation = Quaternion.RotateTowards(gun.rotation, rotation, 420 * Time.deltaTime);
			float desired = ready ? Mathf.Lerp(0.34f, 0.43f, Mathf.Abs(side) / 0.23f) : 0.22f;
			extension = Mathf.MoveTowards(extension, desired, 1.6f * Time.deltaTime);
			gun.SetPositionAndRotation(pivot + rotation * new Vector3(0, -0.057f, extension), rotation);
		}

		private void Awake()
		{
			animator = GetComponent<Animator>();
			animator.applyRootMotion = false;
			animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
			Transform head = animator.GetBoneTransform(HumanBodyBones.Head);
			leftEye = animator.GetBoneTransform(HumanBodyBones.LeftEye) ?? head.Find("Bip01 LEye");
			rightEye = animator.GetBoneTransform(HumanBodyBones.RightEye) ?? head.Find("Bip01 REye");
			leftShoulder = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
			rightShoulder = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
			graph = PlayableGraph.Create("Bot");
			graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
			mixer = AnimationMixerPlayable.Create(graph, 4);
			AnimationPlayableOutput output = AnimationPlayableOutput.Create(graph, "Locomotion", animator);
			output.SetSourcePlayable(mixer);

			idle = Connect("m_idle_neutral_01", 0);
			walk = Connect("m_walk_fast_01", 1);
			run = Connect("m_run_neutral", 2);
			crouch = Connect("m_crouch_idle", 3);
			previousPosition = transform.position;
			graph.Play();
		}

		private AnimationClipPlayable Connect(string name, int port)
		{
			foreach (AnimationClip clip in Resources.LoadAll<AnimationClip>("Bot/" + name))
			{
				if (!clip.humanMotion || clip.name.StartsWith("__preview__")) continue;
				AnimationClipPlayable motion = AnimationClipPlayable.Create(graph, clip);
				motion.SetApplyFootIK(false);
				motion.SetApplyPlayableIK(true);
				graph.Connect(motion, 0, mixer, port);
				return motion;
			}
			throw new System.InvalidOperationException($"No Humanoid clip in {name}");
		}

		private void LateUpdate()
		{
			Vector3 step = transform.position - previousPosition;
			previousPosition = transform.position;
			step.y = 0;
			float distance = step.magnitude;
			float currentSpeed = distance / Mathf.Max(0.001f, Time.deltaTime);
			Speed = Mathf.MoveTowards(Speed, Mathf.Min(currentSpeed, Bot.CoverSpeed), Time.deltaTime * acceleration);

			float moving = Mathf.InverseLerp(0.08f, 1.1f, Speed);
			float running = Mathf.InverseLerp(1.55f, 2.6f, Speed);
			float low = Crouch;
			mixer.SetInputWeight(0, (1 - moving) * (1 - low));
			mixer.SetInputWeight(1, moving * (1 - running) * (1 - low));
			mixer.SetInputWeight(2, moving * running * (1 - low));
			mixer.SetInputWeight(3, low);

			Vector3 forward = transform.parent.forward;
			float sign = Vector3.Dot(step, forward) < -distance * 0.5f ? -1 : 1;
			float yaw = Vector3.SignedAngle(forward, step * sign, Vector3.up);
			gaitYaw = Mathf.MoveTowards(gaitYaw, Mathf.Clamp(yaw, -55, 55) * moving, 270 * Time.deltaTime);
			transform.localRotation = Quaternion.Euler(0, gaitYaw, 0);

			if (distance > 0.001f) strideDirection = step * (sign / distance);
			float strideLength = Mathf.Lerp(Mathf.Lerp(1.6f, 2.3f, running), CrouchStride, low) * transform.parent.localScale.x;
			stride = Mathf.Repeat(stride + sign * distance / strideLength, 1);
			idle.SetTime(Time.time % idle.GetAnimationClip().length);
			crouch.SetTime(Time.time % crouch.GetAnimationClip().length);
			walk.SetTime(stride * walk.GetAnimationClip().length);
			run.SetTime(stride * run.GetAnimationClip().length);
			graph.Evaluate(0);
		}

		private void PlantFeet()
		{
			Vector3 up = transform.parent.up;
			if (Crouch <= 0 && up == Vector3.up) return;
			Quaternion level = Quaternion.FromToRotation(up, Vector3.up);
			Vector3 origin = transform.position;
			Vector3 left = origin + level * (animator.GetIKPosition(AvatarIKGoal.LeftFoot) - origin);
			Vector3 right = origin + level * (animator.GetIKPosition(AvatarIKGoal.RightFoot) - origin);
			float scale = transform.parent.localScale.x;
			float lift = (origin.y + 0.07f * scale - Mathf.Min(left.y, right.y)) * Crouch;
			Vector3 adjust = Vector3.up * lift;
			// The crouch clip is stationary. Alternate the planted foot with distance travelled.
			float weight = Crouch * Mathf.InverseLerp(0.02f, 0.16f, Speed) * scale * (CrouchStride / 1.4f);
			float phase = stride * 2 * Mathf.PI;
			Vector3 offset = strideDirection * (Mathf.Cos(phase) * 0.22f * weight);
			float stepHeight = Mathf.Sin(phase) * 0.09f * weight;
			left += offset + Vector3.up * Mathf.Max(0, -stepHeight);
			right += -offset + Vector3.up * Mathf.Max(0, stepHeight);
			// Bend the upper body further into the peek while keeping the feet level and the head on the sight line.
			Quaternion bend = Quaternion.Slerp(Quaternion.identity, Quaternion.Inverse(level), 0.55f);
			Vector3 eye = origin + up * (BotCover.EyeHeight - Depth) * scale;
			// The clip carries the eyes 38 cm forward. Sit back and lower the hips while the feet stay planted.
			Vector3 tuck = transform.forward * (0.17f * Crouch) + up * Mathf.Max(0, Depth - BotCover.ClipDrop);
			animator.bodyPosition = eye + bend * (animator.bodyPosition - eye) - tuck * scale;
			animator.bodyRotation = bend * animator.bodyRotation;
			Plant(AvatarIKGoal.LeftFoot, left + adjust, level);
			Plant(AvatarIKGoal.RightFoot, right + adjust, level);
		}

		private void Plant(AvatarIKGoal foot, Vector3 point, Quaternion level)
		{
			Quaternion rotation = level * animator.GetIKRotation(foot);
			animator.SetIKPositionWeight(foot, 1);
			animator.SetIKRotationWeight(foot, 1);
			animator.SetIKPosition(foot, point);
			animator.SetIKRotation(foot, rotation);
		}

		private void OnAnimatorIK(int layerIndex)
		{
			PlantFeet();
			animator.SetLookAtWeight(1, 0.12f, 0.85f);
			animator.SetLookAtPosition(gun.position + gun.forward * 8);
			Vector3 trigger = grip.position - gun.forward * 0.055f;
			Vector3 support = grip.position - gun.up * 0.02f;
			float right = (gripSide + 1) * 0.5f;
			animator.SetIKPositionWeight(AvatarIKGoal.RightHand, 1);
			animator.SetIKPosition(AvatarIKGoal.RightHand, Vector3.Lerp(support + gun.right * 0.07f, trigger, right));
			animator.SetIKPositionWeight(AvatarIKGoal.LeftHand, 1);
			animator.SetIKPosition(AvatarIKGoal.LeftHand, Vector3.Lerp(trigger, support - gun.right * 0.07f, right));
		}

		private void OnDestroy()
		{
			if (graph.IsValid()) graph.Destroy();
		}
	}
}
