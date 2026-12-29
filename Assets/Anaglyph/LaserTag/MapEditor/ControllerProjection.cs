using Anaglyph.XR;
using Anaglyph.XR.PassthroughCamera;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace Anaglyph.LaserTag.MapEditor
{
	/// <summary>Projects a small patch of the physical camera image onto the tracked controller.</summary>
	internal sealed class ControllerProjection
	{
		private const int TextureSize = 256;
		private const long MaxAgeNs = 120_000_000;

		private static readonly int CameraCrop = Shader.PropertyToID("_CameraCrop");
		private static readonly int ModelToLens = Shader.PropertyToID("_ModelToLens");
		private static readonly int CropIntrinsics = Shader.PropertyToID("_CropIntrinsics");

		private readonly ARCameraManager manager;
		private readonly HeadPoseHistory heads;
		private readonly Material occluder;
		private readonly (long time, Pose grip)[] samples = new (long, Pose)[24];
		private int count;
		private LensPosition preferredLens;
		private LensPosition calibratedLens;
		private Pose lensInHead;
		private Vector2Int imageSize;
		private long exposure;
		private long retryAfter;
		private Texture2D crop;
		private Material projected;

		public ControllerProjection(ARCameraManager manager, HeadPoseHistory heads, Material occluder)
		{
			this.manager = manager;
			this.heads = heads;
			this.occluder = occluder;
		}

		public void Clear()
		{
			count = 0;
			exposure = 0;
		}

		public void Release()
		{
			Clear();
			if (projected) Object.Destroy(projected);
			if (crop) Object.Destroy(crop);
			projected = null;
			crop = null;
		}

		public Material Update(bool left, Matrix4x4 gripToWorld, Matrix4x4 modelToGrip, Bounds bounds)
		{
			if (Application.platform != RuntimePlatform.Android || !manager || !manager.isActiveAndEnabled ||
			    PassthroughFrames.ForceCamera2 ||
			    !MetaPassthroughCamera.IsActive(manager) || !manager.subsystem.running)
			{
				Clear();
				return occluder;
			}

			LensPosition lens = left ? LensPosition.Left : LensPosition.Right;
			if (preferredLens != lens) Clear();
			preferredLens = lens;
			long now = HeadPoseHistory.MonotonicNs();
			Matrix4x4 grip = MainXRRig.TrackingSpace.worldToLocalMatrix * gripToWorld;
			samples[count++ % samples.Length] = (now, new Pose(grip.GetPosition(), grip.rotation));

			// Run after localization and player masks have had first access to the camera in Update.
			if (now >= retryAfter && MetaPassthroughCamera.TryAcquireFrame(manager, out PassthroughFrame frame, lens))
			{
				using XRCpuImage image = frame.image;
				if (frame.timestampNs > exposure && now - frame.timestampNs <= MaxAgeNs)
					Capture(frame, modelToGrip, bounds);
			}

			return exposure > 0 && now - exposure <= MaxAgeNs ? projected : occluder;
		}

		private void Capture(PassthroughFrame frame, Matrix4x4 modelToGrip, Bounds bounds)
		{
			XRCpuImage image = frame.image;
			if (!TryGetGrip(frame.timestampNs, out Pose grip) || !heads.TryGetLocalPose(frame.timestampNs, out Pose head) ||
			    !image.FormatSupported(TextureFormat.RGBA32) || Mathf.Min(image.width, image.height) < TextureSize) return;

			if (frame.lensPosition != calibratedLens || image.dimensions != imageSize)
			{
				if (!AndroidCamExtrinsicsHelper.TryFindCameraExtrinsics(manager.currentFacingDirection,
					    image.dimensions, frame.lensPosition, out Pose pose, out _))
				{
					retryAfter = frame.timestampNs + 1_000_000_000;
					return;
				}
				lensInHead = pose;
				calibratedLens = frame.lensPosition;
				imageSize = image.dimensions;
			}

			// The exposure fixes the UVs in model space. Rendering still uses the latest tracked pose.
			Pose camera = lensInHead.GetTransformedBy(head);
			Matrix4x4 modelToLens = Matrix4x4.TRS(camera.position, camera.rotation, Vector3.one).inverse
				* Matrix4x4.TRS(grip.position, grip.rotation, Vector3.one) * modelToGrip;
			if (!TryCrop(bounds, modelToLens, frame.intrinsics, imageSize, out RectInt rect, out Vector4 intrinsics)) return;

			if (!crop)
			{
				crop = new Texture2D(TextureSize, TextureSize, TextureFormat.RGBA32, false)
				{
					name = "Controller camera crop", wrapMode = TextureWrapMode.Clamp
				};
				projected = new Material(occluder);
				projected.SetTexture(CameraCrop, crop);
			}

			XRCpuImage.ConversionParams conversion = new()
			{
				inputRect = rect,
				outputDimensions = new Vector2Int(TextureSize, TextureSize),
				outputFormat = TextureFormat.RGBA32,
				transformation = XRCpuImage.Transformation.None
			};
			try
			{
				image.Convert(conversion, crop.GetRawTextureData<byte>());
			}
			catch (System.InvalidOperationException)
			{
				// A native camera conversion can fail during a stream restart.
				Clear();
				retryAfter = frame.timestampNs + 1_000_000_000;
				return;
			}
			crop.Apply(false);
			projected.SetMatrix(ModelToLens, modelToLens);
			projected.SetVector(CropIntrinsics, intrinsics);
			exposure = frame.timestampNs;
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

		private static bool TryCrop(Bounds bounds, Matrix4x4 modelToLens, XRCameraIntrinsics k, Vector2Int size,
			out RectInt rect, out Vector4 intrinsics)
		{
			rect = default;
			intrinsics = default;
			// Image row zero is the top row, uploaded as texture row zero.
			float sx = k.resolution.x > 0 ? (float)size.x / k.resolution.x : 1;
			float sy = k.resolution.y > 0 ? (float)size.y / k.resolution.y : 1;
			float fx = k.focalLength.x * sx, fy = -k.focalLength.y * sy;
			float cx = k.principalPoint.x * sx + 0.5f, cy = k.principalPoint.y * sy + 0.5f;
			Vector2 min = Vector2.positiveInfinity, max = Vector2.negativeInfinity;
			for (int i = 0; i < 8; i++)
			{
				Vector3 corner = new((i & 1) == 0 ? bounds.min.x : bounds.max.x,
					(i & 2) == 0 ? bounds.min.y : bounds.max.y, (i & 4) == 0 ? bounds.min.z : bounds.max.z);
				Vector3 p = modelToLens.MultiplyPoint3x4(corner);
				if (p.z <= 0.01f) return false;
				Vector2 pixel = new(cx + fx * p.x / p.z, cy + fy * p.y / p.z);
				min = Vector2.Min(min, pixel);
				max = Vector2.Max(max, pixel);
			}
			if (max.x <= 0 || max.y <= 0 || min.x >= size.x || min.y >= size.y) return false;

			// Keep crop origins and extents aligned with the 2x2 chroma samples of YUV420.
			int width = Mathf.Clamp(Mathf.CeilToInt(max.x - min.x) + 4, TextureSize, size.x) & ~1;
			int height = Mathf.Clamp(Mathf.CeilToInt(max.y - min.y) + 4, TextureSize, size.y) & ~1;
			int x = Mathf.Clamp(Mathf.RoundToInt((min.x + max.x - width) / 2), 0, size.x - width) & ~1;
			int y = Mathf.Clamp(Mathf.RoundToInt((min.y + max.y - height) / 2), 0, size.y - height) & ~1;
			rect = new RectInt(x, y, width, height);
			intrinsics = new Vector4(fx / width, fy / height, (cx - x) / width, (cy - y) / height);
			return true;
		}
	}
}
