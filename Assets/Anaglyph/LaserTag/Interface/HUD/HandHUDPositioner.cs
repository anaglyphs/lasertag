using Anaglyph.XR;
using Anaglyph.XR.Input;
using UnityEngine;

namespace Anaglyph.LaserTag.Interface.HUD
{
	[DefaultExecutionOrder(999999)]
	public class HandHUDPositioner : MonoBehaviour
	{
		[SerializeField] public float horizontalOffset = 0.15f;

		private HandInput follow;
		public event System.Action<HandInput> Positioned = delegate { };

		// 1 puts the HUD left of the controller: toward the body for a right-handed player
		public static int ControllerSide => Dominance.Hand == Handedness.Right ? 1 : -1;

		public void SetHand(HandInput hand)
		{
			follow = hand;
		}

		private void LateUpdate()
		{
			if (follow == null || !follow.IsTracking || MainXRRig.Instance == null) return;

			Pose pose = PoseBesideHand(follow, horizontalOffset * ControllerSide);
			transform.SetPositionAndRotation(pose.position, pose.rotation);
			Positioned.Invoke(follow);
		}

		/// <summary>Beside the hand as the head sees it, facing the head. Needs the rig's camera.</summary>
		public static Pose PoseBesideHand(HandInput hand, float metersToTheLeft)
		{
			Transform camTrans = MainXRRig.Camera.transform;
			Vector3 camPos = camTrans.position;

			// hand poses share the camera's parent frame
			Vector3 handPos = camTrans.parent.TransformPoint(hand.Position);

			Vector3 lookDir = (handPos - camPos).normalized;
			float upLerp = Mathf.Abs(Vector3.Dot(camTrans.forward, Vector3.up));
			Vector3 lookUpDir = Vector3.Lerp(Vector3.up, camTrans.up, upLerp);
			Vector3 position = handPos + Vector3.Cross(lookDir, lookUpDir).normalized * metersToTheLeft;

			return new Pose(position, Quaternion.LookRotation((position - camPos).normalized, lookUpDir));
		}
	}
}
