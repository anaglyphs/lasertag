using System;
using System.Threading;
using Anaglyph.XR.PassthroughCamera;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>Pinhole intrinsics in an image's pixels, y down, origin at the top-left pixel's center.</summary>
	[Serializable]
	public struct PinholeCamera
	{
		public float fx, fy, cx, cy;

		public PinholeCamera(float fx, float fy, float cx, float cy)
		{
			this.fx = fx;
			this.fy = fy;
			this.cx = cx;
			this.cy = cy;
		}

		/// <summary>Unit ray through a pixel, in Unity camera space (x right, y up, z forward).</summary>
		public float3 Ray(float2 pixel) => math.normalize(new float3((pixel.x - cx) / fx, -(pixel.y - cy) / fy, 1));

		/// <summary>Pixel a Unity camera-space point projects to; false behind the camera.</summary>
		public bool Project(float3 p, out float2 pixel)
		{
			pixel = default;
			if (p.z <= 1e-3f) return false;
			pixel = new float2(cx + fx * p.x / p.z, cy - fy * p.y / p.z);
			return true;
		}

		public override string ToString() => $"f=({fx:F1}, {fy:F1}) c=({cx:F1}, {cy:F1})";
	}

	/// <summary>A square grayscale camera image and its calibration at capture time.</summary>
	public sealed class CapturedImage : IDisposable
	{
		public int Size { get; }
		/// <summary>Grayscale, 0..1, row 0 on top.</summary>
		public NativeArray<float> pixels;

		public CapturedImage() : this(XFeatExtractor.Width) { }

		internal CapturedImage(int size)
		{
			Size = size;
			pixels = new NativeArray<float>(size * size, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
		}

		public PinholeCamera intrinsics;

		/// <summary>The lens in tracking-space coordinates at capture time (Unity camera axes).</summary>
		public Pose cameraInTrackingSpace;

		/// <summary>The lens in world coordinates, through the tracking space's pose at capture.</summary>
		public Pose cameraInWorld;

		/// <summary>The tracking space's world pose the frame was placed with.</summary>
		public Pose trackingSpace;

		public long timestampNs;

		/// <summary>Head rotation speed around capture, degrees per second: motion blur's proxy.</summary>
		public float angularSpeed;

		/// <summary>Where the camera's frame lies in <see cref="pixels"/> (min x, min y, max x, max y): all of it.</summary>
		public float4 content;

		/// <summary>XR Simulation's rendered readback rather than a physical sensor.</summary>
		public bool rendered;

		public void Dispose()
		{
			if (pixels.IsCreated) pixels.Dispose();
		}
	}

	internal enum FrameAcquisition
	{
		NoFrame,
		NoPose,
		Blurred,
		Captured
	}

	/// <summary>
	/// Grabs the passthrough camera's latest CPU image through
	/// <see cref="PassthroughFrames"/> (or AR Foundation's generic image, as on phones), crops
	/// the frame's center square into a grayscale input with matching intrinsics, and places
	/// the lens in the world at the frame's capture time through <see cref="HeadPoseHistory"/>.
	/// </summary>
	public sealed class PassthroughCapture : IDisposable
	{
		private readonly ARCameraManager cameraManager;
		private NativeArray<byte> gray;
		private NativeArray<Sample> samples;
		private int2 sampledDimensions;
		private JobHandle resample;
		private LensCalibration calibration;
		private bool loggedSize;

		/// <summary>XR Simulation's readback has its first row at the bottom.</summary>
		public bool simulatorMirrorY = true;

		/// <summary>Above 0: XR Simulation's frames are center-cropped to this width over height, as a phone's 4:3 sensor sees.</summary>
		public static float CropRenderedFramesToAspectForTests;

		public PassthroughCapture(ARCameraManager cameraManager)
		{
			this.cameraManager = cameraManager;
		}

		/// <summary>Whether the camera hands out an image right now. Never on a headset whose camera apps can't read.</summary>
		public bool CanAcquireImage()
		{
			if (!TryAcquireCalibratedImage(out PassthroughFrame frame, out _, out _)) return false;
			frame.image.Dispose();
			return true;
		}

		private bool TryAcquireCalibratedImage(out PassthroughFrame frame, out Pose lensPose, out bool generic)
		{
			frame = default;
			lensPose = Pose.identity;
			generic = false;
			if (cameraManager == null) return false;

			if (!PassthroughFrames.TryAcquire(cameraManager, out frame))
			{
				// A missed exposure on a known camera has no generic substitute with the same lens and timestamp.
				if (!PassthroughFrames.GenericImageAllowed || MetaPassthroughCamera.IsActive(cameraManager) ||
				    SpacesPassthroughCamera.IsActive(cameraManager) || PassthroughFrames.UsesCamera2(cameraManager)) return false;
				if (!cameraManager.TryGetIntrinsics(out frame.intrinsics) ||
				    !cameraManager.TryAcquireLatestCpuImage(out frame.image)) return false;
				generic = true;
			}

			bool accepted = false;
			try
			{
				XRCameraIntrinsics k = frame.intrinsics;
				bool calibrated = k.focalLength.x > 0 && k.focalLength.y > 0 &&
				                  float.IsFinite(k.focalLength.sqrMagnitude + k.principalPoint.sqrMagnitude);
				if (!calibrated && !(Application.isEditor && frame.image.format is (XRCpuImage.Format.BGRA32 or XRCpuImage.Format.RGBA32)))
					return false;

				if (frame.lensInHead.HasValue)
				{
					lensPose = frame.lensInHead.Value;
					float length = Quaternion.Dot(lensPose.rotation, lensPose.rotation);
					if (!float.IsFinite(length + lensPose.position.sqrMagnitude) || length < 0.5f) return false;
				}
				else if (Application.platform == RuntimePlatform.Android && !HandheldAR.IsActive &&
				         !calibration.TryGet(cameraManager, frame.image.dimensions, frame.lensPosition, out lensPose))
					return false;

				accepted = true;
				return true;
			}
			finally
			{
				if (!accepted) frame.image.Dispose();
			}
		}

		/// <summary>A borrowed camera image. Pose and blur are available before the first pixel is read.</summary>
		internal readonly struct Exposure : IDisposable
		{
			public readonly XRCpuImage image;
			public readonly XRCameraIntrinsics intrinsics;
			public readonly int quarterTurns;

			public Exposure(XRCpuImage image, XRCameraIntrinsics intrinsics, int quarterTurns)
			{
				this.image = image;
				this.intrinsics = intrinsics;
				this.quarterTurns = quarterTurns;
			}

			public void Dispose() => image.Dispose();
		}

		/// <summary>
		/// Fills <paramref name="into"/> from the camera's latest image. False when no image,
		/// intrinsics or historical head pose is available for it.
		/// </summary>
		/// <param name="fallbackTimestampNs">The frame event's timestamp, used when the per-eye API is absent.</param>
		/// <param name="maxAngularSpeed">A frame taken while the head turned faster than this (°/s) is given up before converting it: false, with <see cref="CapturedImage.angularSpeed"/> set.</param>
		public bool TryCapture(CapturedImage into, long? fallbackTimestampNs = null, float maxAngularSpeed = float.PositiveInfinity)
		{
			if (Acquire(into, fallbackTimestampNs, maxAngularSpeed, out Exposure exposure) != FrameAcquisition.Captured) return false;
			using (exposure)
			{
				if (!TrySchedulePixels(exposure, into, background: false)) return false;
				resample.Complete();
				return true;
			}
		}

		internal FrameAcquisition Acquire(CapturedImage into, long? fallbackTimestampNs, float maxAngularSpeed, out Exposure exposure)
		{
			using AndroidTrace trace = new("PassthroughCapture.TryCapture");
			exposure = default;
			into.angularSpeed = 0;
			into.timestampNs = 0;
			if (HeadPoseHistory.Instance == null || MainXRRig.Instance == null) return FrameAcquisition.NoPose;

			if (!TryAcquireCalibratedImage(out PassthroughFrame frame, out Pose lensPose, out bool generic)) return FrameAcquisition.NoFrame;
			XRCpuImage image = frame.image;
			bool ownsImage = true;
			try
			{
				long timestampNs = frame.timestampNs;
				if (generic)
				{
					if (HandheldAR.Runtime != HandheldAR.Provider.None && !HeadPoseHistory.Instance.SamplesAreCameraFrames)
						return FrameAcquisition.NoPose;

					// a phone's latest image can be a frame newer than the last frame event: its own stamp finds its pose
					if (HeadPoseHistory.Instance.SamplesAreCameraFrames && image.timestamp > 0)
						timestampNs = (long)Math.Round(image.timestamp * 1e9);
					else if (fallbackTimestampNs.HasValue)
						timestampNs = fallbackTimestampNs.Value;
					else
						return FrameAcquisition.NoPose;

#if UNITY_EDITOR
					// XR Simulation renders its camera from an Update, before the head moves to
					// this frame's pose: the image shows where the head was a frame earlier
					// (measured exactly with SimCaptureTiming), stamped with this frame's time
					if (HeadPoseHistory.Instance != null && HeadPoseHistory.Instance.TryGetPreviousSampleTime(timestampNs, out long previous))
						timestampNs = previous;
#endif
				}

				into.timestampNs = timestampNs;
				if (!HeadPoseHistory.Instance.TryGetLocalPose(timestampNs, out Pose head)) return FrameAcquisition.NoPose;

				// motion blur: how far the head turned over the 30 ms before capture
				bool hasPreviousPose = HeadPoseHistory.Instance.TryGetLocalPose(timestampNs - 30_000_000, out Pose before);
				into.angularSpeed = hasPreviousPose
					? Quaternion.Angle(before.rotation, head.rotation) / 0.03f
					: float.PositiveInfinity;
				if (into.angularSpeed > maxAngularSpeed) return hasPreviousPose ? FrameAcquisition.Blurred : FrameAcquisition.NoPose;

				// XFeat's descriptors aren't rotation-invariant: a phone held upright sees its scene
				// a quarter turn off, so every frame is turned to keep gravity pointing down the image
				Quaternion sensorRotation = head.rotation * lensPose.rotation;
				int quarterTurns = QuarterTurnsToUpright(sensorRotation);

				into.cameraInTrackingSpace = new Pose(head.position + head.rotation * lensPose.position,
					sensorRotation * Quaternion.AngleAxis(90 * quarterTurns, Vector3.forward));

				Transform space = MainXRRig.TrackingSpace;
				into.trackingSpace = new Pose(space.position, space.rotation);
				into.cameraInWorld = new Pose(space.TransformPoint(into.cameraInTrackingSpace.position),
					space.rotation * into.cameraInTrackingSpace.rotation);
				exposure = new Exposure(image, frame.intrinsics, quarterTurns);
				ownsImage = false;
				return FrameAcquisition.Captured;
			}
			finally
			{
				if (ownsImage) image.Dispose();
			}
		}

		internal bool TrySchedulePixels(Exposure exposure, CapturedImage into, bool background = true)
		{
			using AndroidTrace trace = new("PassthroughCapture.Resample");
			XRCameraIntrinsics intrinsics = exposure.intrinsics;
			int quarterTurns = exposure.quarterTurns;
			if (!TryGetGrayscale(exposure.image, out NativeArray<byte> source, out int sourceStride, out int width, out int height, out into.rendered)) return false;
			int sourceOffsetX = 0, sourceOffsetY = 0;
			int uncroppedWidth = width, uncroppedHeight = height;
			float cropAspect = CropRenderedFramesToAspectForTests;
			if (into.rendered && cropAspect > 0)
			{
				if (width > height * cropAspect)
				{
					int cropped = Mathf.RoundToInt(height * cropAspect);
					sourceOffsetX = (width - cropped) / 2;
					width = cropped;
				}
				else
				{
					int cropped = Mathf.RoundToInt(width / cropAspect);
					sourceOffsetY = (height - cropped) / 2;
					height = cropped;
				}
			}
			if (width < 2 || height < 2) return false;
			if (!loggedSize)
			{
				// which camera mode the runtime picked: AR Foundation can't choose one on Quest
				loggedSize = true;
				Debug.Log($"[{nameof(PassthroughCapture)}] camera frames are {width}×{height}");
			}

			// intrinsics of the full image; XR Simulation reports none, so take its render camera's
			float fx = intrinsics.focalLength.x, fy = intrinsics.focalLength.y;
			float cx = intrinsics.principalPoint.x, cy = intrinsics.principalPoint.y;
			if (into.rendered && (fx <= 0 || fy <= 0 || !float.IsFinite(fx + fy + cx + cy)))
			{
				fy = fx = uncroppedHeight * 0.5f * MainXRRig.Camera.projectionMatrix.m11;
				cx = uncroppedWidth * 0.5f;
				cy = uncroppedHeight * 0.5f;
			}
			else
			{
				float sx = intrinsics.resolution.x > 0 ? (float)uncroppedWidth / intrinsics.resolution.x : 1;
				float sy = intrinsics.resolution.y > 0 ? (float)uncroppedHeight / intrinsics.resolution.y : 1;
				fx *= sx;
				fy *= sy;
				cx *= sx;
				cy *= sy;
			}

			cx -= sourceOffsetX;
			cy -= sourceOffsetY;

			// the frame's center square fills the model's square input: a 4:3 frame keeps its
			// full height and loses the ends of its width
			int size = into.Size;
			float scale = (float)size / math.min(width, height);
			float x0 = (width - size / scale) * 0.5f, y0 = (height - size / scale) * 0.5f;
			PinholeCamera sensorIntrinsics = new(fx * scale, fy * scale, (cx - x0 + 0.5f) * scale - 0.5f, (cy - y0 + 0.5f) * scale - 0.5f);

			// A sensor plane expires on release. The simulator already writes into this owned buffer.
			if (background && !into.rendered)
			{
				using AndroidTrace copy = new("PassthroughCapture.CopyLuma");
				EnsureGray(source.Length);
				NativeArray<byte>.Copy(source, gray, source.Length);
				source = gray;
			}

			PrepareSamples(width, height);
			resample = new ResampleJob
			{
				src = source,
				srcStride = sourceStride,
				srcOffset = sourceOffsetY * sourceStride + sourceOffsetX,
				samples = samples,
				quarterTurns = quarterTurns,
				size = size,
				dst = into.pixels,
			}.ScheduleBatch(size, size == GridSize ? 16 : 6);
			if (background) JobHandle.ScheduleBatchedJobs();

			into.content = new float4(0, 0, size, size);
			into.intrinsics = TurnIntrinsics(sensorIntrinsics, quarterTurns, size);
			return true;
		}

		internal async Awaitable FinishPixelsAsync(CancellationToken cancellation)
		{
			using AndroidTrace.Latency latency = new("PassthroughCapture.Resample latency");
			try
			{
				while (!resample.IsCompleted) await Awaitable.NextFrameAsync(cancellation);
			}
			finally
			{
				resample.Complete();
			}
		}

		// a turn of 90° about the view axis takes the camera's right to its up (Unity's z rotation),
		// so the turned camera's up is, per turn: up, -right, -up, right
		private static int QuarterTurnsToUpright(Quaternion sensorInTrackingSpace)
		{
			float upAlongGravity = (sensorInTrackingSpace * Vector3.up).y;
			float rightAlongGravity = (sensorInTrackingSpace * Vector3.right).y;
			if (math.abs(upAlongGravity) >= math.abs(rightAlongGravity)) return upAlongGravity >= 0 ? 0 : 2;
			return rightAlongGravity >= 0 ? 3 : 1;
		}

		// output pixel (x, y) of the turned image samples sensor-oriented pixel (u, v):
		// one turn: x = N-1-v, y = u
		private static PinholeCamera TurnIntrinsics(PinholeCamera c, int quarterTurns, int size)
		{
			float last = size - 1;
			return quarterTurns switch
			{
				1 => new PinholeCamera(c.fy, c.fx, last - c.cy, c.cx),
				2 => new PinholeCamera(c.fx, c.fy, last - c.cx, last - c.cy),
				3 => new PinholeCamera(c.fy, c.fx, c.cy, last - c.cx),
				_ => c,
			};
		}

		// the luma plane itself for the sensor's YUV, valid until the image is disposed; the
		// simulator's color readback converted
		private bool TryGetGrayscale(XRCpuImage image, out NativeArray<byte> pixels, out int stride, out int width, out int height, out bool rendered)
		{
			width = image.width;
			height = image.height;
			rendered = false;
			pixels = default;
			stride = width;

			switch (image.format)
			{
				case XRCpuImage.Format.AndroidYuv420_888:
				case XRCpuImage.Format.IosYpCbCr420_8BiPlanarFullRange:
				case XRCpuImage.Format.OneComponent8:
				{
					XRCpuImage.Plane luma = image.GetPlane(0);
					if (luma.pixelStride != 1 || luma.rowStride < width || luma.data.Length < (height - 1) * luma.rowStride + width) return false;
					pixels = luma.data;
					stride = luma.rowStride;
					return true;
				}

				case XRCpuImage.Format.BGRA32:
				case XRCpuImage.Format.RGBA32:
					rendered = true;
					EnsureGray(width * height);
					image.ConvertToGrayscale(gray, simulatorMirrorY);
					pixels = gray;
					return true;

				default:
					Debug.LogWarning($"[{nameof(PassthroughCapture)}] unsupported camera image format {image.format}");
					return false;
			}
		}

		private void EnsureGray(int size)
		{
			if (gray.IsCreated && gray.Length >= size) return;
			if (gray.IsCreated) gray.Dispose();
			gray = new NativeArray<byte>(size, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
		}

		public void Dispose()
		{
			resample.Complete();
			if (samples.IsCreated) samples.Dispose();
			if (gray.IsCreated) gray.Dispose();
		}

		private const int GridSize = XFeatExtractor.Width;

		private struct Sample
		{
			public int2 start;
			public float2 weight;
		}

		// Both networks sample the same centered square. A row and a column share this lookup table.
		private void PrepareSamples(int width, int height)
		{
			int2 dimensions = new(width, height);
			if (sampledDimensions.Equals(dimensions)) return;
			if (!samples.IsCreated)
				samples = new NativeArray<Sample>(GridSize, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

			float scale = (float)GridSize / math.min(width, height);
			float2 crop = ((float2)dimensions - GridSize / scale) * 0.5f;
			for (int i = 0; i < GridSize; i++)
			{
				float2 pixel = math.clamp((i + 0.5f) / scale - 0.5f + crop, 0f, (float2)(dimensions - 1));
				int2 start = math.min((int2)pixel, dimensions - 2);
				samples[i] = new Sample { start = start, weight = pixel - start };
			}

			sampledDimensions = dimensions;
		}

		[BurstCompile]
		private struct ResampleJob : IJobParallelForBatch
		{
			[ReadOnly] public NativeArray<byte> src;
			[ReadOnly] public NativeArray<Sample> samples;
			public int srcStride, srcOffset, quarterTurns, size;
			[WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> dst;

			public void Execute(int firstRow, int rowCount)
			{
				if (size == GridSize)
				{
					for (int y = firstRow; y < firstRow + rowCount; y++)
					for (int x = 0; x < GridSize; x++) dst[y * GridSize + x] = SamplePixel(x, y);
					return;
				}

				// Six rows at 192 span 17 rows at 544. Adjacent sky pixels share the boundary samples.
				Span<float> row = stackalloc float[GridSize];
				Span<float> sums = stackalloc float[size];
				int cachedRow = -1;
				float step = (float)GridSize / size;
				for (int y = firstRow; y < firstRow + rowCount; y++)
				{
					int y0 = (int)(y * step);
					int y1 = math.min(GridSize, (int)math.ceil((y + 1) * step));
					for (int sy = y0; sy < y1; sy++)
					{
						if (sy != cachedRow)
						{
							for (int sx = 0; sx < GridSize; sx++) row[sx] = SamplePixel(sx, sy);
							cachedRow = sy;
						}

						for (int x = 0; x < size; x++)
						{
							int x0 = (int)(x * step);
							int x1 = math.min(GridSize, (int)math.ceil((x + 1) * step));
							float sum = sy == y0 ? 0 : sums[x];
							for (int sx = x0; sx < x1; sx++) sum += row[sx];
							if (sy == y1 - 1) dst[y * size + x] = sum / ((y1 - y0) * (x1 - x0));
							else sums[x] = sum;
						}
					}
				}
			}

			private float SamplePixel(int x, int y)
			{
				const int last = GridSize - 1;
				int2 sensorPixel = quarterTurns switch
				{
					1 => new int2(y, last - x),
					2 => new int2(last - x, last - y),
					3 => new int2(last - y, x),
					_ => new int2(x, y),
				};
				Sample column = samples[sensorPixel.x], row = samples[sensorPixel.y];
				int i = srcOffset + row.start.y * srcStride + column.start.x;
				float top = math.lerp(src[i], src[i + 1], column.weight.x);
				float bottom = math.lerp(src[i + srcStride], src[i + srcStride + 1], column.weight.x);
				return math.lerp(top, bottom, row.weight.y) * (1f / 255f);
			}
		}
	}
}
