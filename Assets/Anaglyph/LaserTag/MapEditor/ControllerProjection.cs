using System.Collections.Generic;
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
		private const int MinCropSize = 128;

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
		private readonly Dictionary<(int eye, int width, int height), RenderTexture> snapshotPool = new();
		private readonly RenderTexture[] snapshots = new RenderTexture[2];
		private readonly Matrix4x4[] headToLens = new Matrix4x4[2];
		private readonly Matrix4x4[] modelToLens = new Matrix4x4[2];
		private readonly Vector4[] intrinsics = new Vector4[2];
		private readonly (long time, Pose grip)[] samples = new (long, Pose)[24];
		private readonly Plane[] frustum = new Plane[6];
		private readonly LensCalibration[] calibration = new LensCalibration[2];
		private Bounds controllerBounds;
		private Bounds modelBounds;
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

		private struct EyeCopy
		{
			public RenderTexture target;
			public Rect crop;
			public int pixelCount;

			public void Submit(Texture2D source)
			{
				if (pixelCount > 0) Graphics.Blit(source, target, crop.size, crop.position);
			}
		}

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
			foreach (RenderTexture snapshot in snapshotPool.Values) Object.Destroy(snapshot);
			snapshotPool.Clear();
			for (int i = 0; i < cameraImages.Length; i++)
			{
				if (cameraImages[i]) Object.Destroy(cameraImages[i]);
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
			this.modelBounds = modelBounds;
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
			    (snapshots[0] && !snapshots[0].IsCreated()) ||
			    (snapshots[1] && !snapshots[1].IsCreated()))) InvalidateSnapshot();
			if (!VisibleTo(camera, Camera.StereoscopicEye.Left) && !VisibleTo(camera, Camera.StereoscopicEye.Right)) return;
			if (now < retryAfter) return;
			MetaPassthroughCamera.GpuFrame left, right;
			using (new AndroidTrace("ControllerProjection.Acquire"))
			{
				if (!pair.TryAcquire(manager, out left, out right)) return;
			}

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
			if (!PrepareEye(0, left, LensPosition.Left, modelToHead, out EyeCopy leftCopy) ||
			    !PrepareEye(1, right, LensPosition.Right, modelToHead, out EyeCopy rightCopy))
			{
				retryAfter = now + 50_000_000;
				return;
			}
			if (leftCopy.pixelCount + rightCopy.pixelCount == 0)
			{
				InvalidateSnapshot();
				return;
			}

			// The native images are borrowed for one render. Keep both eyes and their capture pose together.
			using (AndroidTrace copy = new("ControllerProjection.SubmitCopies"))
			{
				RenderTexture previous = RenderTexture.active;
				try
				{
					leftCopy.Submit(cameraImages[0]);
					rightCopy.Submit(cameraImages[1]);
				}
				finally
				{
					RenderTexture.active = previous;
				}
				copy.Counter("ControllerProjection.SourcePixels",
					left.texture.width * left.texture.height + right.texture.width * right.texture.height);
				copy.Counter("ControllerProjection.CopiedPixels", leftCopy.pixelCount + rightCopy.pixelCount);
			}
			snapshots[0] = leftCopy.target;
			snapshots[1] = rightCopy.target;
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

		private bool PrepareEye(int eye, MetaPassthroughCamera.GpuFrame frame, LensPosition lens, Matrix4x4 modelToHead,
			out EyeCopy copy)
		{
			copy = default;
			XRTextureDescriptor image = frame.texture;
			Texture2D texture = cameraImages[eye];
			bool needsTexture = !texture || texture.width != image.width || texture.height != image.height ||
			                    texture.format != image.format;
			if (needsTexture)
			{
				Vector2Int size = new(image.width, image.height);
				if (!calibration[eye].TryGet(manager, size, lens, out Pose pose)) return false;
				headToLens[eye] = Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one).inverse;
				if (texture) Object.Destroy(texture);
				cameraImages[eye] = null;
			}

			XRCameraIntrinsics k = frame.intrinsics;
			float width = k.resolution.x > 0 ? k.resolution.x : image.width;
			float height = k.resolution.y > 0 ? k.resolution.y : image.height;
			// Camera coordinates start at the top left. Unity lens space has positive Y up.
			Vector4 lensProjection = new(k.focalLength.x / width, -k.focalLength.y / height,
				(k.principalPoint.x + 0.5f) / width, (k.principalPoint.y + 0.5f) / height);
			modelToLens[eye] = headToLens[eye] * modelToHead;
			RectInt pixels = ProjectBounds(modelToLens[eye], lensProjection, image.width, image.height);
			if (pixels.width == 0)
			{
				// Keep this eye outside the shader's UV range without suppressing the other eye.
				intrinsics[eye] = new Vector4(0, 0, -1, -1);
				return true;
			}

			if (needsTexture)
			{
				cameraImages[eye] = Texture2D.CreateExternalTexture(image.width, image.height, image.format,
					false, false, image.nativeTexture);
				if (!cameraImages[eye]) return false;
			}
			else texture.UpdateExternalTexture(image.nativeTexture);

			Rect crop = new((float)pixels.x / image.width, (float)pixels.y / image.height,
				(float)pixels.width / image.width, (float)pixels.height / image.height);
			intrinsics[eye] = new Vector4(lensProjection.x / crop.width, lensProjection.y / crop.height,
				(lensProjection.z - crop.x) / crop.width, (lensProjection.w - crop.y) / crop.height);

			if (!snapshotPool.TryGetValue((eye, pixels.width, pixels.height), out RenderTexture target))
			{
				target = new RenderTexture(pixels.width, pixels.height, 0, RenderTextureFormat.ARGB32)
				{
					name = $"Controller projection {lens}",
					wrapMode = TextureWrapMode.Clamp
				};
				snapshotPool.Add((eye, pixels.width, pixels.height), target);
			}
			if (!target.IsCreated() && !target.Create()) return false;
			copy = new EyeCopy { target = target, crop = crop, pixelCount = pixels.width * pixels.height };
			return true;
		}

		private RectInt ProjectBounds(Matrix4x4 toLens, Vector4 k, int width, int height)
		{
			Vector3 min = modelBounds.min;
			Vector3 max = modelBounds.max;
			Vector2 lower = Vector2.positiveInfinity;
			Vector2 upper = Vector2.negativeInfinity;
			bool behindLens = false;
			for (int i = 0; i < 8; i++)
			{
				Vector3 corner = new((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y,
					(i & 4) == 0 ? min.z : max.z);
				Vector3 p = toLens.MultiplyPoint3x4(corner);
				if (p.z <= 0)
				{
					behindLens = true;
					continue;
				}
				Vector2 uv = new(k.z + k.x * p.x / p.z, k.w + k.y * p.y / p.z);
				lower = Vector2.Min(lower, uv);
				upper = Vector2.Max(upper, uv);
			}

			if (lower.x > upper.x) return default;
			// A box crossing the lens plane can project past all of its front corners.
			if (behindLens) return new RectInt(0, 0, width, height);
			if (upper.x < 0 || upper.y < 0 || lower.x > 1 || lower.y > 1) return default;

			// Keep a texel for bilinear filtering and reuse sizes between poses (128, 192, 256, 384, ...).
			lower = Vector2.Max(lower, Vector2.zero);
			upper = Vector2.Min(upper, Vector2.one);
			int left = Mathf.Max(0, Mathf.FloorToInt(lower.x * width) - 1);
			int top = Mathf.Max(0, Mathf.FloorToInt(lower.y * height) - 1);
			int right = Mathf.Min(width, Mathf.CeilToInt(upper.x * width) + 1);
			int bottom = Mathf.Min(height, Mathf.CeilToInt(upper.y * height) + 1);
			int required = Mathf.Max(MinCropSize, Mathf.Max(right - left, bottom - top));
			int side = Mathf.NextPowerOfTwo(required);
			if (side * 3 / 4 >= required) side = side * 3 / 4;
			int w = Mathf.Min(side, width);
			int h = Mathf.Min(side, height);
			return new RectInt(Mathf.Clamp((left + right - w) / 2, 0, width - w),
				Mathf.Clamp((top + bottom - h) / 2, 0, height - h), w, h);
		}

		private void HandleCameraEnd(ScriptableRenderContext context, Camera camera)
		{
			if (camera == renderingCamera) ReleasePair();
		}

		private void ReleasePair()
		{
			if (renderingCamera is null) return;
			using AndroidTrace trace = new("ControllerProjection.Release");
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
