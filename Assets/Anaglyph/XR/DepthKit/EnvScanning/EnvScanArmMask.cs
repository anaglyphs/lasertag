using Anaglyph.Debugging;
using UnityEngine;

namespace Anaglyph.XR.DepthKit.EnvScanning
{
	/// <summary>
	/// Fits a Unity capsule from the estimated shoulder to the tracked hand,
	/// with limited extra width for a bent arm.
	/// </summary>
	[RequireComponent(typeof(EnvScanMask), typeof(MeshFilter))]
	public class EnvScanArmMask : MonoBehaviour
	{
		public enum Side { Left = -1, Right = 1 }

		[SerializeField] private Transform head;
		[SerializeField] private Transform hand;
		[SerializeField] private Side side = Side.Right;

		[SerializeField] private float shoulderBelowHead = 0.25f;
		[SerializeField] private float shoulderOutFromHead = 0.18f;
		[SerializeField] private float shoulderBehindHead = 0.1f;
		[SerializeField] private float upperArmLength = 0.32f;
		[SerializeField] private float armThickness = 0.08f;
		[SerializeField] private float maxBendPadding = 0.03f;
		[SerializeField] private float reachPastHand = 0.12f;
		[SerializeField] private float minClearanceFromEye = 0.08f;

		private Mesh capsule;
		private Material previewMaterial;

		private void Start()
		{
			capsule = GetComponent<MeshFilter>().sharedMesh;
			previewMaterial = GetComponent<EnvScanMask>().Renderer.sharedMaterial;
		}

		private void LateUpdate()
		{
			Vector3 headPos = head.position;
			Vector3 headRightFlat = Vector3.ProjectOnPlane(head.right, Vector3.up).normalized;
			Vector3 headBackFlat = Vector3.Cross(Vector3.up, headRightFlat);
			Vector3 shoulder = headPos + Vector3.down * shoulderBelowHead
			                           + headBackFlat * shoulderBehindHead
			                           + headRightFlat * ((int)side * shoulderOutFromHead);

			Vector3 shoulderToHand = hand.position - shoulder;
			float shoulderToHandDist = shoulderToHand.magnitude;
			Vector3 armDir = shoulderToHandDist > 0.001f ? shoulderToHand / shoulderToHandDist : Vector3.down;
			Vector3 tip = hand.position + armDir * reachPastHand;

			float extension = Mathf.InverseLerp(upperArmLength, 2f * upperArmLength, shoulderToHandDist);
			float radius = armThickness + maxBendPadding * (1f - extension);

			EnvScanMask.FitCapsule(transform, shoulder, tip, radius, minClearanceFromEye, headPos);

			if (AnaglyphDebugging.DebugMode)
				Graphics.RenderMesh(new RenderParams(previewMaterial), capsule, 0, transform.localToWorldMatrix);
		}
	}
}
