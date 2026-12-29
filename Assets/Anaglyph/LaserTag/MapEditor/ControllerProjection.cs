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
		private const long MaxAgeNs = 120_000_000;

		private static readonly int CameraLeft = Shader.PropertyToID("_CameraLeft");
		private static readonly int CameraRight = Shader.PropertyToID("_CameraRight");
		private static readonly int ModelToLens = Shader.PropertyToID("_ModelToLens");
		private static readonly int Intrinsics = Shader.PropertyToID("_Intrinsics");
		private static readonly int HasPair = Shader.PropertyToID("_HasPair");

		private readonly ARCameraManager manager;
		private readonly HeadPoseHistory heads;
		private readonly Material occluder;
		private readonly MetaPassthroughCamera.StereoGpuPair pair = new();
		private readonly Texture2D[] textures = new Texture2D[2];
		private readonly Matrix4x4[] headToLens = new Matrix4x4[2];
		private readonly Matrix4x4[] modelToLens = new Matrix4x4[2];
		private readonly Vector4[] intrinsics = new Vector4[2];
		private readonly (long time, Pose grip)[] samples = new (long, Pose)[24];
		private int count;
		private bool leftHand;
		private int preparedFrame = -1;
		private long retryAfter;
		private Matrix4x4 modelToGrip;
		private Material projected;
		private Camera renderingCamera;

		public ControllerProjection(ARCameraManager manager, HeadPoseHistory heads, Material occluder)
		{
			this.manager = manager;
			this.heads = heads;
			this.occluder = occluder;
		}

		public void Clear()
		{
			count = 0;
			preparedFrame = -1;
			ReleasePair();
		}

		public void Release()
		{
			Clear();
			if (!projected) return;
			RenderPipelineManager.beginCameraRendering -= HandleCameraBegin;
			RenderPipelineManager.endCameraRendering -= HandleCameraEnd;
			Object.Destroy(projected);
			projected = null;
			for (int i = 0; i < textures.Length; i++)
			{
				if (textures[i]) Object.Destroy(textures[i]);
				textures[i] = null;
			}
		}

		public Material Prepare(bool left, Matrix4x4 gripToWorld, Matrix4x4 modelToGrip)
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
			if (now < retryAfter || !pair.TryAcquire(manager, out MetaPassthroughCamera.GpuFrame left,
				    out MetaPassthroughCamera.GpuFrame right)) return;

			renderingCamera = camera;
			// Both textures belong to the same capture request. Their descriptors carry no timestamp.
			long exposure = System.Math.Max(left.timestampNs, right.timestampNs);
			Matrix4x4 modelToHead;
			if (exposure > 0)
			{
				if (now - exposure > MaxAgeNs || !TryGetGrip(exposure, out Pose grip) ||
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
			if (!BindEye(0, left, LensPosition.Left, modelToHead) ||
			    !BindEye(1, right, LensPosition.Right, modelToHead))
			{
				retryAfter = now + 1_000_000_000;
				return;
			}

			projected.SetMatrixArray(ModelToLens, modelToLens);
			projected.SetVectorArray(Intrinsics, intrinsics);
			projected.SetTexture(CameraLeft, textures[0]);
			projected.SetTexture(CameraRight, textures[1]);
			projected.SetFloat(HasPair, 1);
		}

		private bool BindEye(int eye, MetaPassthroughCamera.GpuFrame frame, LensPosition lens, Matrix4x4 modelToHead)
		{
			XRTextureDescriptor image = frame.texture;
			Texture2D texture = textures[eye];
			if (!texture || texture.width != image.width || texture.height != image.height || texture.format != image.format)
			{
				Vector2Int size = new(image.width, image.height);
				if (!AndroidCamExtrinsicsHelper.TryFindCameraExtrinsics(manager.currentFacingDirection,
					    size, lens, out Pose pose, out _)) return false;
				headToLens[eye] = Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one).inverse;
				if (texture) Object.Destroy(texture);
				textures[eye] = Texture2D.CreateExternalTexture(image.width, image.height, image.format,
					false, false, image.nativeTexture);
				if (!textures[eye]) return false;
			}
			else texture.UpdateExternalTexture(image.nativeTexture);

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
			projected.SetFloat(HasPair, 0);
			projected.SetTexture(CameraLeft, null);
			projected.SetTexture(CameraRight, null);
			pair.Release();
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
