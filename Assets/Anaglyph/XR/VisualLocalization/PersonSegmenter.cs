using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.InferenceEngine;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.XR.ARSubsystems;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>Segments up to four people from one exposure and the devices projected into it.</summary>
	public sealed class PersonSegmenter : IDisposable
	{
		public const int MaxBatch = 4;
		public const int Size = 128;
		public const int InputSize = 64;
		public const float SupportThreshold = 1.046f;
		private const int InputPixels = InputSize * InputSize;
		private const int MaskPixels = Size * Size;
		public const int MaskBytes = MaskPixels / 8;
		private const int MapSize = 16;
		private const int MapPixels = MapSize * MapSize;
		private const int Channels = 8;
		private const int DevicesPerCrop = 6;
		private static readonly ProfilerMarker ScheduleMarker = new("PersonSegmenter.Schedule");
		private static readonly ProfilerMarker CompleteMarker = new("PersonSegmenter.Complete");

		public enum Observation : byte { Rejected, Absent, Accepted }

		public struct Device
		{
			public Vector2 pixel, down;
			public float depth;
			public bool handheld;
		}

		// A foreground capsule in sensor pixels. Zero radius means no tracking.
		public struct Occluder
		{
			public float2 start, end;
			public float radius;

			internal readonly bool Intersects(float2 center, float2 extent) =>
				radius > 0 && math.all(math.min(start, end) - radius <= center + extent) &&
				math.all(math.max(start, end) + radius >= center - extent);

			public readonly bool Covers(float2 pixel)
			{
				if (radius <= 0) return false;
				float2 offset = pixel - start;
				float2 axis = end - start;
				float t = math.saturate(math.dot(offset, axis) / math.max(1e-6f, math.lengthsq(axis)));
				return math.lengthsq(offset - t * axis) <= radius * radius;
			}
		}

		private struct Window
		{
			public float2 center, right, down;
		}

		private struct Guide
		{
			public float2 position;
			public float scale, depth, phone;
		}

		private struct Result
		{
			public Observation observation;
			public float2 centroid;
			public bool foregroundOnly;
		}

		private readonly Worker worker;
		private readonly Tensor<float> imageInput, deviceInput;
		private readonly CPUTensorData imageData, deviceData;
		private NativeArray<Window> windows;
		private NativeArray<Guide> guides;
		private readonly NativeArray<float> rgb, maps;
		private NativeArray<byte> binary, support;
		private NativeArray<Result> results;
		private Tensor<float> logits, checks;
		private AndroidTrace.Latency pendingInference;
		private int2 lastPixel;
		private Occluder first, second;
		private int count;

		public bool Busy => logits != null;
		public bool Ready => Busy && logits.IsReadbackRequestDone() && checks.IsReadbackRequestDone();

		public PersonSegmenter(string resource)
		{
			Model model = ModelLoader.Load(Resources.Load<ModelAsset>(resource));
			if (model.inputs.Count != 2 || model.inputs[0].name != "rgb" || model.inputs[1].name != "devices" ||
			    !model.outputs.Exists(output => output.name == "logit") ||
			    !model.outputs.Exists(output => output.name == "checks"))
				throw new ArgumentException("Expected RGB and device inputs with mask and quality outputs.", nameof(resource));

			TensorShape images = AllowPartialBatch(model, 0, 3, InputSize);
			TensorShape devices = AllowPartialBatch(model, 1, Channels, MapSize);
			worker = new Worker(model, BackendType.CPU);
			imageInput = new Tensor<float>(images, clearOnInit: false);
			deviceInput = new Tensor<float>(devices, clearOnInit: false);
			imageData = CPUTensorData.Pin(imageInput);
			deviceData = CPUTensorData.Pin(deviceInput);
			// These views belong to the full-capacity tensors, including during partial batches.
			rgb = imageData.array.GetNativeArrayHandle<float>();
			maps = deviceData.array.GetNativeArrayHandle<float>();
			windows = new(MaxBatch, Allocator.Persistent);
			guides = new(MaxBatch * DevicesPerCrop, Allocator.Persistent);
			binary = new(MaxBatch * MaskPixels, Allocator.Persistent);
			support = new(MaxBatch * MaskBytes, Allocator.Persistent);
			results = new(MaxBatch, Allocator.Persistent);
		}

		private static TensorShape AllowPartialBatch(Model model, int index, int channels, int side)
		{
			Model.Input input = model.inputs[index];
			TensorShape shape = input.shape.ToTensorShape();
			if (shape != new TensorShape(MaxBatch, channels, side, side) || input.dataType != DataType.Float)
				throw new ArgumentException($"Unexpected person segmentation input {input.name} {shape}");

			// The exports differ only in their batch dimension. All spatial resizes use scale factors.
			input.shape = new DynamicTensorShape(-1, channels, side, side);
			model.inputs[index] = input;
			return shape;
		}

		public void Dispose()
		{
			pendingInference.Dispose();
			pendingInference = default;
			worker.Dispose();
			imageInput.Dispose();
			deviceInput.Dispose();
			windows.Dispose();
			guides.Dispose();
			binary.Dispose();
			support.Dispose();
			results.Dispose();
		}

		public void SetCrop(int slot, Vector2 center, Vector2 right, Vector2 down,
			IReadOnlyList<Device> devices, int target)
		{
			windows[slot] = new Window { center = center - Vector2.one * 0.5f, right = right, down = down };

			// Different focal lengths can make the two crop axes non-orthogonal in sensor pixels.
			float determinant = right.x * down.y - right.y * down.x;
			Vector2 rowX = new Vector2(down.y, -down.x) / determinant;
			Vector2 rowY = new Vector2(-right.y, right.x) / determinant;
			Vector2 InCrop(Vector2 v) => new(Vector2.Dot(rowX, v), Vector2.Dot(rowY, v));
			Guide Project(Device device) => new()
			{
				position = InCrop(device.pixel - center) + Vector2.one * 0.5f,
				scale = InCrop(device.down).magnitude,
				depth = device.depth,
				phone = device.handheld ? 1 : 0
			};

			int first = slot * DevicesPerCrop;
			int end = first + DevicesPerCrop;
			guides[first] = Project(devices[target]);
			int used = first + 1;
			for (int i = 0; i < devices.Count; i++)
			{
				if (i == target || devices[i].depth <= 0) continue;
				Guide guide = Project(devices[i]);
				float2 position = guide.position;
				if (position.x <= -0.85f || position.x >= 1.85f || position.y <= -1.25f || position.y >= 1.8f)
					continue;

				// The target owns the first slot. Prefer the closest projections in a crowd.
				int at = used;
				float distance = math.lengthsq(position - 0.5f);
				while (at > first + 1 && math.lengthsq(guides[at - 1].position - 0.5f) > distance)
				{
					if (at < end) guides[at] = guides[at - 1];
					at--;
				}
				if (at == end) continue;
				guides[at] = guide;
				if (used < end) used++;
			}
			while (used < end) guides[used++] = default;
		}

		public void Schedule(in CameraPixels image, int batch, Occluder first = default, Occluder second = default)
		{
			if (Busy || batch < 1 || batch > MaxBatch) throw new InvalidOperationException();
			using AndroidTrace trace = new("PersonSegmenter.Schedule");
			trace.Counter("PersonSegmenter.BatchSize", batch);
			using ProfilerMarker.AutoScope marker = ScheduleMarker.Auto();
			lastPixel = image.lastPixel;
			this.first = first;
			this.second = second;
			count = batch;
			imageInput.Reshape(new TensorShape(batch, 3, InputSize, InputSize));
			deviceInput.Reshape(new TensorShape(batch, Channels, MapSize, MapSize));

			// Finish all reads from borrowed camera memory before returning it to the provider.
			using (new AndroidTrace("PersonSegmenter.PrepareCrops"))
			{
				CropJob crops = new()
				{
					camera = image, windows = windows, guides = guides, rgb = rgb, maps = maps
				};
				JobHandle previous = JobHandle.CombineDependencies(imageData.reuse, deviceData.reuse);
				if (batch == 1 && previous.IsCompleted)
				{
					previous.Complete();
					crops.Run(1);
					imageData.fence = deviceData.fence = default;
				}
				else
				{
					JobHandle prepared = crops.Schedule(batch, 1, previous);
					imageData.fence = deviceData.fence = prepared;
					prepared.Complete();
				}
			}

			worker.SetInput(0, imageInput);
			worker.SetInput(1, deviceInput);
			using (new AndroidTrace("PersonSegmenter.ScheduleNetwork"))
				worker.Schedule();
			logits = (Tensor<float>)worker.PeekOutput("logit");
			checks = (Tensor<float>)worker.PeekOutput("checks");
			if (logits.shape.length != batch * InputPixels || checks.shape.length != batch * 2)
				throw new InvalidOperationException("Unexpected person segmentation output shape.");
			pendingInference = new("PersonSegmenter.Pending latency");
			JobHandle.ScheduleBatchedJobs();
		}

		public void Complete()
		{
			pendingInference.Dispose();
			pendingInference = default;
			using AndroidTrace trace = new("PersonSegmenter.Complete");
			using ProfilerMarker.AutoScope marker = CompleteMarker.Auto();
			using (new AndroidTrace("PersonSegmenter.FinishOutputs"))
			{
				logits.CompleteAllPendingOperations();
				checks.CompleteAllPendingOperations();
			}
			new MaskJob
			{
				logits = logits.AsReadOnlyNativeArray(), checks = checks.AsReadOnlyNativeArray(),
				windows = windows, lastPixel = lastPixel, pixels = binary, support = support, results = results, count = count,
				first = first, second = second
			}.Run();
			logits = null;
			checks = null;
		}

		public bool ForegroundOnly(int slot) => results[slot].foregroundOnly;

		// Strong pixels of an accepted result, packed least significant bit first.
		public ReadOnlySpan<byte> SupportMask(int slot) =>
			support.AsReadOnlySpan().Slice(slot * MaskBytes, MaskBytes);

		public Observation CopyResult(int slot, NativeArray<byte> pixels, out Vector2 centroid)
		{
			Result result = results[slot];
			centroid = result.centroid;
			if (result.observation == Observation.Accepted)
				NativeArray<byte>.Copy(binary, slot * MaskPixels, pixels, 0, MaskPixels);
			return result.observation;
		}

		public ReadOnlySpan<float> DeviceMaps(int slot) =>
			maps.AsReadOnlySpan().Slice(slot * Channels * MapPixels, Channels * MapPixels);

		public void CopyRgb(int slot, NativeArray<byte> destination)
		{
			new RgbJob { input = rgb, slot = slot, output = destination }.Run();
		}

		public void CopyContext(in CameraPixels image, int slot, int side, float scale, NativeArray<byte> destination)
		{
			new ContextJob
			{
				camera = image, window = windows[slot], side = side, scale = scale, output = destination
			}.Run();
		}

		// The worker owns the completed outputs until the next schedule. Rejections may have no binary pixels.
		public Observation CopyPrediction(int slot, NativeArray<half> scores, NativeArray<byte> mask,
			out float presence, out float quality)
		{
			ReadOnlySpan<float> values = ((Tensor<float>)worker.PeekOutput("checks")).AsReadOnlySpan();
			presence = values[slot * 2];
			quality = values[slot * 2 + 1];
			Observation observation = results[slot].observation;
			new PredictionJob
			{
				input = ((Tensor<float>)worker.PeekOutput("logit")).AsReadOnlyNativeArray(),
				slot = slot, binary = binary, accepted = observation == Observation.Accepted, scores = scores, mask = mask
			}.Run();
			return observation;
		}

		[BurstCompile]
		private struct RgbJob : IJob
		{
			[ReadOnly] public NativeArray<float> input;
			[WriteOnly] public NativeArray<byte> output;
			public int slot;

			public void Execute()
			{
				for (int i = 0; i < InputPixels; i++)
				for (int channel = 0; channel < 3; channel++)
					output[3 * i + channel] = (byte)math.round((input[(slot * 3 + channel) * InputPixels + i] + 1) * 127.5f);
			}
		}

		[BurstCompile]
		private struct PredictionJob : IJob
		{
			[ReadOnly] public NativeArray<float>.ReadOnly input;
			[ReadOnly] public NativeArray<byte> binary;
			[WriteOnly] public NativeArray<half> scores;
			[WriteOnly] public NativeArray<byte> mask;
			public int slot;
			public bool accepted;

			public void Execute()
			{
				for (int i = 0; i < InputPixels; i++) scores[i] = (half)input[slot * InputPixels + i];
				if (!accepted) return;
				for (int i = 0; i < MaskPixels; i += 8)
				{
					int bits = 0;
					for (int bit = 0; bit < 8; bit++)
						if (binary[slot * MaskPixels + i + bit] != 0) bits |= 1 << bit;
					mask[i / 8] = (byte)bits;
				}
			}
		}

		/// <summary>Borrowed Android YUV420 planes shared by model input and wider reference crops.</summary>
		public struct CameraPixels
		{
			[ReadOnly] public NativeArray<byte> luma, blue, red;
			public int3 row, step;
			public int2 lastPixel;

			public CameraPixels(XRCpuImage image)
			{
				XRCpuImage.Plane y = image.GetPlane(0);
				XRCpuImage.Plane u = image.GetPlane(1);
				XRCpuImage.Plane v = image.GetPlane(2);
				luma = y.data;
				blue = u.data;
				red = v.data;
				row = new int3(y.rowStride, u.rowStride, v.rowStride);
				step = new int3(y.pixelStride, u.pixelStride, v.pixelStride);
				lastPixel = new int2(image.width - 1, image.height - 1);
			}

			private float3 Color(int x, int y)
			{
				if (x < 0 || y < 0 || x > lastPixel.x || y > lastPixel.y) return new float3(114);
				int3 i = row * new int3(y, y / 2, y / 2) + step * new int3(x, x / 2, x / 2);
				float brightness = (luma[i.x] - 16) * 1.164f;
				float u = blue[i.y] - 128;
				float v = red[i.z] - 128;
				return math.clamp(brightness + new float3(1.596f * v, -0.392f * u - 0.813f * v, 2.017f * u), 0, 255);
			}

			internal float3 Sample(float2 p)
			{
				int2 a = (int2)math.floor(p);
				float2 t = p - a;
				float3 top = math.lerp(Color(a.x, a.y), Color(a.x + 1, a.y), t.x);
				float3 bottom = math.lerp(Color(a.x, a.y + 1), Color(a.x + 1, a.y + 1), t.x);
				return math.lerp(top, bottom, t.y);
			}
		}

		[BurstCompile]
		private struct ContextJob : IJob
		{
			public CameraPixels camera;
			public Window window;
			public int side;
			public float scale;
			[WriteOnly] public NativeArray<byte> output;

			public void Execute()
			{
				for (int y = 0; y < side; y++)
				for (int x = 0; x < side; x++)
				{
					float2 uv = ((new float2(x, y) + 0.5f) / side - 0.5f) * scale;
					float3 c = math.round(camera.Sample(window.center + uv.x * window.right + uv.y * window.down));
					int i = (y * side + x) * 3;
					output[i] = (byte)c.x;
					output[i + 1] = (byte)c.y;
					output[i + 2] = (byte)c.z;
				}
			}
		}

		/// <summary>Each lane owns one contiguous RGB crop and its eight spatial channels.</summary>
		[BurstCompile]
		private struct CropJob : IJobParallelFor
		{
			public CameraPixels camera;
			[ReadOnly] public NativeArray<Window> windows;
			[ReadOnly] public NativeArray<Guide> guides;
			[WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> rgb, maps;

			public void Execute(int slot)
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				FixedString64Bytes traceName = "PersonSegmenter.CropJob";
				using AndroidTrace trace = new(ref traceName.ElementAt(0));
#endif
				Window window = windows[slot];
				for (int y = 0; y < InputSize; y++)
				for (int x = 0; x < InputSize; x++)
				{
					float2 uv = (new float2(x, y) + 0.5f) / InputSize - 0.5f;
					float2 p = window.center + uv.x * window.right + uv.y * window.down;
					float3 c = camera.Sample(p) / 127.5f - 1;
					int i = slot * 3 * InputPixels + y * InputSize + x;
					rgb[i] = c.x;
					rgb[i + InputPixels] = c.y;
					rgb[i + 2 * InputPixels] = c.z;
				}
				EncodeDevices(slot);
			}

			private static float2 Stamp(float2 offset, float scale, float phone)
			{
				float2 p = offset / scale;
				float2 device = p / new float2(0.097f, 0.106f);
				float2 torso = (p - new float2(0, 0.294f - 0.126f * phone)) / new float2(0.139f + 0.04f * phone, 0.28f);
				return math.exp(-0.5f * new float2(math.lengthsq(device), math.lengthsq(torso)));
			}

			private void EncodeDevices(int slot)
			{
				int first = slot * DevicesPerCrop;
				Guide target = guides[first];
				float scale = math.clamp(target.scale, 0.24f, 1.35f);
				float2 aspect = new(1.0472f / 1.54f, 1);
				for (int y = 0; y < MapSize; y++)
				for (int x = 0; x < MapSize; x++)
				{
					float2 uv = (new float2(x, y) + 0.5f) / MapSize;
					float2 own = Stamp((uv - target.position) * aspect, scale, target.phone);
					float3 other = 0;
					float2 depth = 0;
					for (int j = first + 1; j < first + DevicesPerCrop; j++)
					{
						Guide guide = guides[j];
						if (guide.depth <= 0) break;
						float2 offset = (uv - guide.position) * aspect;
						float2 prior = Stamp(offset, scale, guide.phone);
						other = math.max(other, new float3(prior, prior.y * guide.phone));
						// Only the depth channels vary the footprint with the other person's distance.
						float2 body = Stamp(offset, math.clamp(guide.scale, 0.12f, 2.5f), guide.phone);
						float delta = target.depth - guide.depth;
						float weight = math.cmax(body) * math.min(math.abs(delta) / 1.4f, 1);
						if (delta > 0) depth.x = math.max(depth.x, weight);
						else depth.y = math.max(depth.y, weight);
					}
					int pixel = slot * Channels * MapPixels + y * MapSize + x;
					maps[pixel] = own.x;
					maps[pixel + MapPixels] = own.y;
					maps[pixel + 2 * MapPixels] = own.y * target.phone;
					maps[pixel + 3 * MapPixels] = other.x;
					maps[pixel + 4 * MapPixels] = other.y;
					maps[pixel + 5 * MapPixels] = other.z;
					maps[pixel + 6 * MapPixels] = depth.x;
					maps[pixel + 7 * MapPixels] = depth.y;
				}
			}
		}

		/// <summary>Upsamples logits at pixel centers and validates only the part inside the camera.</summary>
		[BurstCompile]
		private struct MaskJob : IJob
		{
			private const int MinSupport = 41;
			public Occluder first, second;
			[ReadOnly] public NativeArray<float>.ReadOnly logits, checks;
			[ReadOnly] public NativeArray<Window> windows;
			[WriteOnly] public NativeArray<byte> pixels;
			public NativeArray<byte> support;
			[WriteOnly] public NativeArray<Result> results;
			public int2 lastPixel;
			public int count;

			public void Execute()
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				FixedString64Bytes traceName = "PersonSegmenter.MaskJob";
				using AndroidTrace trace = new(ref traceName.ElementAt(0));
#endif
				for (int slot = 0; slot < count; slot++) results[slot] = Measure(slot);
			}

			private Result Measure(int slot)
			{
				float presence = checks[2 * slot];
				if (presence < 0) return new Result { observation = Observation.Absent };
				if (!(presence >= 0 && checks[2 * slot + 1] >= -0.5f)) return default;
				int start = slot * InputPixels;
				float peak = -float.MaxValue;
				for (int i = 0; i < InputPixels; i++) peak = math.max(peak, logits[start + i]);
				if (!(peak >= 2.625f)) return default;

				Window window = windows[slot];
				float2 extent = (math.abs(window.right) + math.abs(window.down)) * 0.5f;
				bool clipped = math.any(window.center - extent < 0) || math.any(window.center + extent > (float2)lastPixel);
				bool checkFirst = first.Intersects(window.center, extent);
				bool checkSecond = second.Intersects(window.center, extent);
				int firstCount = 0, secondCount = 0;
				int3 sums = 0;
				for (int i = 0; i < MaskBytes; i++) support[slot * MaskBytes + i] = 0;
				for (int y = 0; y < Size; y++)
				{
					int y0 = start + InputSize * math.max(0, (y - 1) >> 1);
					int y1 = start + InputSize * math.min(InputSize - 1, (y + 1) >> 1);
					float ty = (y & 1) == 0 ? 0.75f : 0.25f;
					for (int x = 0; x < Size; x++)
					{
						int pixel = slot * MaskPixels + y * Size + x;
						if (clipped)
						{
							float2 uv = (new float2(x, y) + 0.5f) / Size - 0.5f;
							float2 p = window.center + uv.x * window.right + uv.y * window.down;
							if (math.any(p < 0) || math.any(p > (float2)lastPixel))
							{
								pixels[pixel] = 0;
								continue;
							}
						}
						int x0 = math.max(0, (x - 1) >> 1);
						int x1 = math.min(InputSize - 1, (x + 1) >> 1);
						float tx = (x & 1) == 0 ? 0.75f : 0.25f;
						float top = math.lerp(logits[y0 + x0], logits[y0 + x1], tx);
						float bottom = math.lerp(logits[y1 + x0], logits[y1 + x1], tx);
						float value = math.lerp(top, bottom, ty);
						// Both nonzero levels occlude. The preview dims the weaker outline.
						bool strong = value >= SupportThreshold;
						pixels[pixel] = (byte)(strong ? 255 : value >= 0 ? 128 : 0);
						if (!strong) continue;
						support[pixel >> 3] |= (byte)(1 << (pixel & 7));
						sums += new int3(x, y, 1);
						if (checkFirst || checkSecond)
						{
							float2 uv = (new float2(x, y) + 0.5f) / Size - 0.5f;
							float2 p = window.center + uv.x * window.right + uv.y * window.down;
							if (checkFirst && first.Covers(p)) firstCount++;
							if (checkSecond && second.Covers(p)) secondCount++;
						}
					}
				}
				if (sums.z < MinSupport) return default;
				float2 center = ((float2)sums.xy / sums.z + 0.5f) / Size - 0.5f;
				if (math.abs(center.x) * 1.0472f > 0.245f) return default;
				// A distant player can fit inside the projected hand. Require a hand-sized prediction too.
				float supportArea = math.abs(window.right.x * window.down.y - window.right.y * window.down.x) * sums.z / MaskPixels;
				return new Result
				{
					observation = Observation.Accepted, centroid = center,
					foregroundOnly = (firstCount * 10 >= sums.z * 9 && supportArea >= first.radius * first.radius) ||
					                 (secondCount * 10 >= sums.z * 9 && supportArea >= second.radius * second.radius)
				};
			}
		}
	}
}
