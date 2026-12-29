using Anaglyph.XR;
using Anaglyph.XR.PassthroughCamera;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>Projects the synchronized physical camera views onto the tracked controller.</summary>
	internal sealed class ControllerProjection
	{
		private const long MaxCaptureAgeNs = 120_000_000;
		private const long MaxSnapshotHoldNs = 500_000_000;
		private const float VisibilityPadding = 0.05f;

		private static readonly int CameraLeft = Shader.PropertyToID("_CameraLeft");
		private static readonly int CameraRight = Shader.PropertyToID("_CameraRight");
		private static readonly int ModelToLens = Shader.PropertyToID("_ModelToLens");
		private static readonly int Intrinsics = Shader.PropertyToID("_Intrinsics");
		private static readonly int HasPair = Shader.PropertyToID("_HasPair");

		private readonly ARCameraManager manager;
		private readonly HeadPoseHistory heads;
		private readonly Material occluder;
		private readonly MetaPassthroughCamera.StereoGpuPair pair = new();
		private readonly Texture2D[] cameraImages = new Texture2D[2];
		private readonly RenderTexture[] snapshots = new RenderTexture[2];
		private readonly Matrix4x4[] headToLens = new Matrix4x4[2];
		private readonly Matrix4x4[] modelToLens = new Matrix4x4[2];
		private readonly Vector4[] intrinsics = new Vector4[2];
		private readonly (long time, Pose grip)[] samples = new (long, Pose)[24];
		private readonly Plane[] frustum = new Plane[6];
		private readonly LensCalibration[] calibration = new LensCalibration[2];
		private Bounds controllerBounds;
		private int count;
		private bool leftHand;
		private int preparedFrame = -1;
		private long retryAfter;
		private long snapshotExposure;
		private long snapshotAccepted;
		private bool hasSnapshot;
		private Matrix4x4 modelToGrip;
		private Material projected;
		private Camera renderingCamera;

		public ControllerProjection(ARCameraManager manager, HeadPoseHistory heads, Material occluder)
		{
			this.manager = manager;
			this.heads = heads;
			this.occluder = occluder;
		}

		// The cached projection is in controller space. Only tracking-space poses change on recenter.
		public void ResetPoseHistory()
		{
			count = 0;
			preparedFrame = -1;
		}

		public void Clear()
		{
			ResetPoseHistory();
			retryAfter = 0;
			ReleasePair();
			InvalidateSnapshot();
		}

		public void Release()
		{
			Clear();
			if (!projected) return;
			RenderPipelineManager.beginCameraRendering -= HandleCameraBegin;
			RenderPipelineManager.endCameraRendering -= HandleCameraEnd;
			Object.Destroy(projected);
			projected = null;
			for (int i = 0; i < cameraImages.Length; i++)
			{
				if (cameraImages[i]) Object.Destroy(cameraImages[i]);
				if (snapshots[i]) Object.Destroy(snapshots[i]);
				cameraImages[i] = null;
				snapshots[i] = null;
			}
		}

		public Material Prepare(bool left, Matrix4x4 gripToWorld, Matrix4x4 modelToGrip, Bounds modelBounds)
		{
			if (Application.platform != RuntimePlatform.Android || !manager || !manager.isActiveAndEnabled ||
			    PassthroughFrames.ForceCamera2 || !MetaPassthroughCamera.IsActive(manager) ||
			    !manager.subsystem.running || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Vulkan)
			{
				Clear();
				return occluder;
			}

			if (!projected)
			{
				projected = new Material(occluder);
				RenderPipelineManager.beginCameraRendering += HandleCameraBegin;
				RenderPipelineManager.endCameraRendering += HandleCameraEnd;
			}

			if (leftHand != left) Clear();
			leftHand = left;
			this.modelToGrip = modelToGrip;
			// Both controller models have uniform scale. Allow for motion between input and rendering.
			Vector3 center = (gripToWorld * modelToGrip).MultiplyPoint3x4(modelBounds.center);
			float radius = modelBounds.extents.magnitude * modelToGrip.MultiplyVector(Vector3.right).magnitude;
			controllerBounds = new Bounds(center, Vector3.one * (2 * (radius + VisibilityPadding)));
			Matrix4x4 grip = MainXRRig.TrackingSpace.worldToLocalMatrix * gripToWorld;
			samples[count++ % samples.Length] = (HeadPoseHistory.MonotonicNs(), new Pose(grip.GetPosition(), grip.rotation));
			preparedFrame = Time.frameCount;
			return projected;
		}

		private void HandleCameraBegin(ScriptableRenderContext context, Camera camera)
		{
			if (preparedFrame != Time.frameCount || camera != MainXRRig.Camera || !camera.stereoEnabled) return;
			ReleasePair();
			long now = HeadPoseHistory.MonotonicNs();
			if (hasSnapshot && (now - snapshotAccepted > MaxSnapshotHoldNs ||
			    !snapshots[0].IsCreated() || !snapshots[1].IsCreated())) InvalidateSnapshot();
			if (!VisibleTo(camera, Camera.StereoscopicEye.Left) && !VisibleTo(camera, Camera.StereoscopicEye.Right)) return;
			if (now < retryAfter || !pair.TryAcquire(manager, out MetaPassthroughCamera.GpuFrame left,
				    out MetaPassthroughCamera.GpuFrame right)) return;

			renderingCamera = camera;
			// Both textures belong to the same capture request. Their descriptors carry no timestamp.
			long exposure = System.Math.Max(left.timestampNs, right.timestampNs);
			Matrix4x4 modelToHead;
			if (exposure > 0)
			{
				if (exposure <= snapshotExposure || now - exposure > MaxCaptureAgeNs || !TryGetGrip(exposure, out Pose grip) ||
				    !heads.TryGetLocalPose(exposure, out Pose head)) return;
				modelToHead = Matrix4x4.TRS(head.position, head.rotation, Vector3.one).inverse
					* Matrix4x4.TRS(grip.position, grip.rotation, Vector3.one) * modelToGrip;
			}
			else
			{
				// A valid GPU pair can arrive without separate camera frame metadata.
				Pose current = samples[(count - 1) % samples.Length].grip;
				modelToHead = camera.transform.worldToLocalMatrix * MainXRRig.TrackingSpace.localToWorldMatrix
					* Matrix4x4.TRS(current.position, current.rotation, Vector3.one) * modelToGrip;
			}
			if (!PrepareEye(0, left, LensPosition.Left, modelToHead) ||
			    !PrepareEye(1, right, LensPosition.Right, modelToHead))
			{
				retryAfter = now + 50_000_000;
				return;
			}

			// The native images are borrowed for one render. Keep both eyes and their capture pose together.
			RenderTexture previous = RenderTexture.active;
			try
			{
				Graphics.Blit(cameraImages[0], snapshots[0]);
				Graphics.Blit(cameraImages[1], snapshots[1]);
			}
			finally
			{
				RenderTexture.active = previous;
			}
			snapshotExposure = exposure;
			snapshotAccepted = now;
			hasSnapshot = true;
			projected.SetMatrixArray(ModelToLens, modelToLens);
			projected.SetVectorArray(Intrinsics, intrinsics);
			projected.SetTexture(CameraLeft, snapshots[0]);
			projected.SetTexture(CameraRight, snapshots[1]);
			projected.SetFloat(HasPair, 1);
		}

		private bool VisibleTo(Camera camera, Camera.StereoscopicEye eye)
		{
			Matrix4x4 viewProjection = camera.GetStereoProjectionMatrix(eye) * camera.GetStereoViewMatrix(eye);
			GeometryUtility.CalculateFrustumPlanes(viewProjection, frustum);
			return GeometryUtility.TestPlanesAABB(frustum, controllerBounds);
		}

		private bool PrepareEye(int eye, MetaPassthroughCamera.GpuFrame frame, LensPosition lens, Matrix4x4 modelToHead)
		{
			XRTextureDescriptor image = frame.texture;
			Texture2D texture = cameraImages[eye];
			if (!texture || texture.width != image.width || texture.height != image.height || texture.format != image.format)
			{
				Vector2Int size = new(image.width, image.height);
				if (!calibration[eye].TryGet(manager, size, lens, out Pose pose)) return false;
				headToLens[eye] = Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one).inverse;
				if (texture) Object.Destroy(texture);
				cameraImages[eye] = Texture2D.CreateExternalTexture(image.width, image.height, image.format,
					false, false, image.nativeTexture);
				if (!cameraImages[eye]) return false;
			}
			else texture.UpdateExternalTexture(image.nativeTexture);

			RenderTexture snapshot = snapshots[eye];
			if (!snapshot || snapshot.width != image.width || snapshot.height != image.height)
			{
				InvalidateSnapshot();
				if (snapshot) Object.Destroy(snapshot);
				snapshot = new RenderTexture(image.width, image.height, 0, RenderTextureFormat.ARGB32)
				{
					name = $"Controller projection {lens}",
					wrapMode = TextureWrapMode.Clamp
				};
				snapshots[eye] = snapshot;
			}
			if (!snapshot.IsCreated() && !snapshot.Create()) return false;

			XRCameraIntrinsics k = frame.intrinsics;
			float width = k.resolution.x > 0 ? k.resolution.x : image.width;
			float height = k.resolution.y > 0 ? k.resolution.y : image.height;
			// Camera coordinates start at the top left. Unity lens space has positive Y up.
			intrinsics[eye] = new Vector4(k.focalLength.x / width, -k.focalLength.y / height,
				(k.principalPoint.x + 0.5f) / width, (k.principalPoint.y + 0.5f) / height);
			modelToLens[eye] = headToLens[eye] * modelToHead;
			return true;
		}

		private void HandleCameraEnd(ScriptableRenderContext context, Camera camera)
		{
			if (camera == renderingCamera) ReleasePair();
		}

		private void ReleasePair()
		{
			if (renderingCamera is null) return;
			renderingCamera = null;
			pair.Release();
		}

		private void InvalidateSnapshot()
		{
			if (!hasSnapshot) return;
			hasSnapshot = false;
			snapshotExposure = 0;
			projected.SetFloat(HasPair, 0);
			projected.SetTexture(CameraLeft, null);
			projected.SetTexture(CameraRight, null);
		}

		private bool TryGetGrip(long time, out Pose grip)
		{
			grip = default;
			for (int i = 2; i <= Mathf.Min(count, samples.Length); i++)
			{
				(long start, Pose a) = samples[(count - i) % samples.Length];
				if (time < start) continue;
				(long end, Pose b) = samples[(count - i + 1) % samples.Length];
				if (time > end || end <= start || end - start > 50_000_000 ||
				    (a.position - b.position).sqrMagnitude > 0.2f * 0.2f) return false;
				float t = (float)(time - start) / (end - start);
				grip = new Pose(Vector3.Lerp(a.position, b.position, t), Quaternion.Slerp(a.rotation, b.rotation, t));
				return true;
			}
			return false;
		}
	}
}
