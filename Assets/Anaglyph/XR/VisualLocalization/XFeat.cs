using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.InferenceEngine;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>
	/// Sparse features of one image: XFeat keypoints in the model image's pixels
	/// (<see cref="XFeatExtractor.Width"/> × <see cref="XFeatExtractor.Height"/>, y down),
	/// strongest first, with unit 64-d descriptors.
	/// </summary>
	public sealed class FeatureSet
	{
		public const int DescriptorSize = 64;

		public int Count;
		public float2[] keypoints;
		public float[] scores;
		/// <summary>
		/// <see cref="Count"/> × <see cref="DescriptorSize"/>, row per keypoint, as half floats:
		/// a unit 64-d descriptor loses nothing a match can tell at 11 bits of mantissa, and
		/// the map holds hundreds of thousands of them.
		/// </summary>
		public half[] descriptors;

		public FeatureSet(int count) : this(new float2[count], new float[count], new half[count * DescriptorSize])
		{
		}

		internal FeatureSet(float2[] keypoints, float[] scores, half[] descriptors)
		{
			Count = keypoints.Length;
			this.keypoints = keypoints;
			this.scores = scores;
			this.descriptors = descriptors;
		}
	}

	internal static class XFeatModels
	{
		public static Model Load(string name)
		{
			ModelAsset asset = Resources.Load<ModelAsset>("XFeat/" + name);
			if (asset == null) throw new InvalidOperationException($"XFeat model Resources/XFeat/{name} is missing");
			return ModelLoader.Load(asset);
		}

		/// <summary>
		/// Spreads inference over frames. On the GPU a shared command buffer batches the dispatches.
		/// A profiled schedule counts iterator steps. Layers that fall back to the CPU
		/// run inside a step, so the final batch drains the iterator.
		/// </summary>
		public static async Awaitable ScheduleAsync(Worker worker, CommandBuffer commands, int layerCount, int frames,
			string traceName, int[] batchEnds = null)
		{
			IEnumerator layers = commands != null ? commands.ScheduleWorkerIterable(worker) : worker.ScheduleIterable();
			int perFrame = frames <= 1 ? int.MaxValue : math.max(1, (layerCount + frames - 1) / frames);
			bool balanced = batchEnds != null && batchEnds[^1] == layerCount;
			int scheduled = 0;
			try
			{
				for (int frame = 0; ; frame++)
				{
					int count = perFrame;
					if (balanced)
					{
						int end = batchEnds[frame];
						count = end == layerCount ? int.MaxValue : end - scheduled;
						scheduled = end;
					}

					bool more = ScheduleBatch(layers, count, traceName);
					Submit(commands);
					if (!more) return;
					await Awaitable.NextFrameAsync();
				}
			}
			catch
			{
				commands?.Clear();
				throw;
			}
		}

		public static bool ScheduleBatch(IEnumerator layers, int perFrame, string traceName)
		{
			using AndroidTrace trace = new(traceName);
			for (int i = 0; i < perFrame; i++)
				if (!layers.MoveNext()) return false;
			return true;
		}

		/// <summary>The command buffer a GPU worker records into, or null for the CPU.</summary>
		public static CommandBuffer CommandsFor(BackendType backend, string name) =>
			backend == BackendType.GPUCompute ? new CommandBuffer { name = name } : null;

		public static void Submit(CommandBuffer commands)
		{
			if (commands == null) return;
			using AndroidTrace trace = new("Inference.SubmitGPUCommands");
			Graphics.ExecuteCommandBuffer(commands);
			commands.Clear();
		}
	}

	/// <summary>
	/// XFeat sparse extraction. The network (see Tools~/export_xfeat.py) is XFeat's plain
	/// layers, returning the descriptor field, each 8×8 cell's keypoint logits and the
	/// reliability map. The keypoint map, its 5×5 NMS, the top-K and descriptor sampling run in
	/// a Burst job: as Inference Engine layers over every pixel they cost a third of the
	/// network on a Quest's CPU, and its GPU TopK ~40× the whole network.
	/// </summary>
	public sealed class XFeatExtractor : IDisposable
	{
		// square, for the 1280×1280 passthrough mode's full field of view, at about the pixel
		// count (and cost) 640×480 had; any multiple of 32 suits the networks, re-exported for
		// it (Tools~/export_xfeat.py, XFEAT_SIZE): XFeat's input and LighterGlue's normalization
		public const int Width = 544, Height = 544, MaxKeypoints = 1024;
		// pixels kept clear of the frame's edge
		private const float PaddingMargin = 8;
		private const int Cell = 8, FieldWidth = Width / Cell, FieldHeight = Height / Cell;

		// Cumulative layer counts for xfeat_dense, balanced by convolution work and CPU memory traffic.
		private static readonly int[] cpuBatchEnds = { 6, 9, 10, 14, 16, 18, 19, 23, 31, 32, 33, 38 };
		private static readonly int[] urgentCpuBatchEnds = { 7, 11, 15, 18, 20, 26, 32, 38 };

		// GPU slices also bound padded convolution work and tensor traffic.
		private static readonly int[] gpuBatchEnds = { 5, 9, 10, 13, 16, 18, 19, 23, 29, 32, 33, 38 };
		private readonly OutputReadback featureReadback, logitReadback, heatReadback;
		private readonly Worker worker;
		private readonly CommandBuffer commands;
		private readonly Tensor<float> input;
		private readonly int layerCount;
		private NativeArray<float2> keypoints;
		private NativeArray<float> scores;
		private NativeArray<half> descriptors;
		private NativeReference<int> count;
		private NativeList<Peak> peaks;
		private bool disposed;

		public bool IsBusy { get; private set; }
		internal bool IsGpuBusy { get; private set; }
		public BackendType Backend { get; }

		/// <summary>Frames each extraction is spread over; 1 or less for all at once.</summary>
		public int FramesPerRun { get; set; }

		/// <param name="backend">GPUCompute, or CPU (Burst jobs on worker threads) to keep it off the render GPU.</param>
		public XFeatExtractor(BackendType backend = BackendType.GPUCompute, int framesPerRun = 1)
		{
			Backend = backend;
			FramesPerRun = framesPerRun;
			Model model = XFeatModels.Load("xfeat_dense");
			layerCount = model.layers.Count;
			try
			{
				keypoints = new NativeArray<float2>(MaxKeypoints, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				scores = new NativeArray<float>(MaxKeypoints, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				descriptors = new NativeArray<half>(MaxKeypoints * FeatureSet.DescriptorSize, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				count = new NativeReference<int>(Allocator.Persistent);
				peaks = new NativeList<Peak>(MaxKeypoints * 4, Allocator.Persistent);
				worker = new Worker(model, backend);
				commands = XFeatModels.CommandsFor(backend, "XFeat");
				input = new Tensor<float>(new TensorShape(1, 1, Height, Width), data: null);
				if (commands != null) ComputeTensorData.Pin(input, clearOnInit: true);
				else CPUTensorData.Pin(input);
				if (backend != BackendType.CPU)
				{
					featureReadback = new OutputReadback();
					logitReadback = new OutputReadback();
					heatReadback = new OutputReadback();
				}
			}
			catch
			{
				Release();
				throw;
			}
		}

		/// <summary>Features of a <see cref="Width"/>×<see cref="Height"/> grayscale image, 0..1, row 0 on top. Null when busy or disposed.</summary>
		/// <param name="content">Where the camera frame lies in the image (min x, min y, max x, max y): no keypoint is taken outside it or near its edge.</param>
		public Awaitable<FeatureSet> ExtractAsync(NativeArray<float> image, float4 content) =>
			RunAsync(image, content, false);

		internal Awaitable<FeatureSet> WarmUpAsync() => RunAsync(default, default, true);

		private async Awaitable<FeatureSet> RunAsync(NativeArray<float> image, float4 content, bool warmUp)
		{
			if (IsBusy || disposed || warmUp && commands == null) return null;
			IsBusy = true;
			IsGpuBusy = Backend != BackendType.CPU;
			try
			{
				using AndroidTrace.Latency latency = new(warmUp ? "XFeat.WarmUp latency" : "XFeat.Extract latency");
				if (!warmUp) input.Upload(image);
				worker.SetInput(0, input);
				await ScheduleNetworkAsync(FramesPerRun, warmUp ? "XFeat.WarmUpBatch" : "XFeat.ScheduleBatch");
				if (disposed) return null;

				Tensor<float> feats = (Tensor<float>)worker.PeekOutput("feats");
				Tensor<float> logits = (Tensor<float>)worker.PeekOutput("logits");
				Tensor<float> heat = (Tensor<float>)worker.PeekOutput("heat");
				if (Backend == BackendType.CPU)
					return await SparsifyAsync(feats, logits, heat, content);

				using (new AndroidTrace.Latency("XFeat.Readback latency"))
				{
					// All three requests must finish before the worker can recycle any output.
					Awaitable<Exception> featuresReady = featureReadback.ReadAsync(feats);
					Awaitable<Exception> logitsReady = logitReadback.ReadAsync(logits);
					Awaitable<Exception> heatReady = heatReadback.ReadAsync(heat);
					Exception featuresError = await featuresReady;
					Exception logitsError = await logitsReady;
					Exception heatError = await heatReady;
					Exception error = featuresError ?? logitsError ?? heatError;
					if (error != null) throw new InvalidOperationException("XFeat readback failed", error);
				}
				IsGpuBusy = false;
				if (disposed || warmUp) return null;
				return await SparsifyAsync(featureReadback.Tensor, logitReadback.Tensor, heatReadback.Tensor, content);
			}
			finally
			{
				IsGpuBusy = false;
				IsBusy = false;
				if (disposed) Release();
			}
		}

		/// <summary>Reusable CPU storage for one dense output, held through the sparsification job.</summary>
		private sealed class OutputReadback : IDisposable
		{
			public Tensor<float> Tensor { get; private set; }
			private NativeArray<float> destination;

			public async Awaitable<Exception> ReadAsync(Tensor<float> source)
			{
				try
				{
					if (source.dataOnBackend is ComputeTensorData data)
					{
						if (Tensor == null)
						{
							Tensor = new Tensor<float>(source.shape, clearOnInit: false);
							destination = CPUTensorData.Pin(Tensor).array.GetNativeArrayHandle<float>();
						}

						AsyncGPUReadbackRequest request = await AsyncGPUReadback.RequestIntoNativeArrayAsync(
							ref destination, data.buffer, source.shape.length * sizeof(float), 0);
						if (request.hasError) return new InvalidOperationException("GPU readback failed");
					}
					else
					{
						Tensor?.Dispose();
						Tensor = null;
						Tensor = await source.ReadbackAndCloneAsync();
						destination = CPUTensorData.Pin(Tensor).array.GetNativeArrayHandle<float>();
					}
					return null;
				}
				catch (Exception error)
				{
					return error;
				}
			}

			public void Dispose() => Tensor?.Dispose();
		}

		private async Awaitable ScheduleNetworkAsync(int frames, string traceName)
		{
			IEnumerator layers = commands != null ? commands.ScheduleWorkerIterable(worker) : worker.ScheduleIterable();
			int[] ends = commands != null ? gpuBatchEnds : cpuBatchEnds;
			if (Backend == BackendType.CPU && frames == urgentCpuBatchEnds.Length) ends = urgentCpuBatchEnds;
			bool balanced = frames == ends.Length && layerCount == ends[^1];
			int batchCount = math.clamp(frames, 1, layerCount);
			int scheduled = 0;
			try
			{
				for (int frame = 0; frame < batchCount && !disposed; frame++)
				{
					int end = balanced ? ends[frame] : (frame + 1) * layerCount / batchCount;
					// The iterator needs one more MoveNext after the last layer to finish the run.
					int batchSize = end >= layerCount ? int.MaxValue : end - scheduled;
					bool more = XFeatModels.ScheduleBatch(layers, batchSize, traceName);
					if (commands != null) XFeatModels.Submit(commands);
					if (!more) return;
					scheduled = end;
					if (commands == null) JobHandle.ScheduleBatchedJobs();
					await Awaitable.NextFrameAsync();
				}
			}
			catch
			{
				commands?.Clear();
				throw;
			}
		}

		private async Awaitable<FeatureSet> SparsifyAsync(Tensor<float> feats, Tensor<float> logits, Tensor<float> heat, float4 content)
		{
			const int d = FeatureSet.DescriptorSize;
			JobHandle handle = default;
			try
			{
				// Wait for all three writers on the job threads and reserve the buffers until the job finishes.
				CPUTensorData featData = CPUTensorData.Pin(feats);
				CPUTensorData logitData = CPUTensorData.Pin(logits);
				CPUTensorData heatData = CPUTensorData.Pin(heat);
				JobHandle inputsReady = JobHandle.CombineDependencies(featData.fence, logitData.fence, heatData.fence);
				handle = new SparsifyJob
				{
					feats = featData.array.AsReadOnlyNativeArray<float>(feats.shape.length),
					logits = logitData.array.AsReadOnlyNativeArray<float>(logits.shape.length),
					heat = heatData.array.AsReadOnlyNativeArray<float>(heat.shape.length),
					keypoints = keypoints,
					scores = scores,
					descriptors = descriptors,
					count = count,
					peaks = peaks,
					content = content + new float4(PaddingMargin, PaddingMargin, -PaddingMargin, -PaddingMargin),
				}.Schedule(inputsReady);
				featData.reuse = handle;
				logitData.reuse = handle;
				heatData.reuse = handle;
				JobHandle.ScheduleBatchedJobs();
				while (!handle.IsCompleted) await Awaitable.NextFrameAsync();
				handle.Complete();

				int n = count.Value;
				FeatureSet result = new(n);
				NativeArray<float2>.Copy(keypoints, result.keypoints, n);
				NativeArray<float>.Copy(scores, result.scores, n);
				NativeArray<half>.Copy(descriptors, result.descriptors, n * d);
				return result;
			}
			finally
			{
				// when the wait is cancelled the job still holds these and the caller's tensors
				handle.Complete();
			}
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			// a run in flight still holds the worker, and lets go of it when it ends
			if (!IsBusy) Release();
		}

		private void Release()
		{
			if (keypoints.IsCreated) keypoints.Dispose();
			if (scores.IsCreated) scores.Dispose();
			if (descriptors.IsCreated) descriptors.Dispose();
			if (count.IsCreated) count.Dispose();
			if (peaks.IsCreated) peaks.Dispose();
			featureReadback?.Dispose();
			logitReadback?.Dispose();
			heatReadback?.Dispose();
			input?.Dispose();
			worker?.Dispose();
			commands?.Release();
		}

		private struct Peak : IComparable<Peak>
		{
			public float score;
			public int index;

			// strongest first, ties to the earlier pixel
			public int CompareTo(Peak other) => other.score != score ? other.score.CompareTo(score) : index.CompareTo(other.index);
		}

		[BurstCompile]
		private struct SparsifyJob : IJob
		{
			/// <summary>Descriptor field, 64 × field: not unit length.</summary>
			[ReadOnly] public NativeArray<float>.ReadOnly feats;
			/// <summary>65 × field: a keypoint at each of a cell's 8×8 pixels (channel = row × 8 + column), and none.</summary>
			[ReadOnly] public NativeArray<float>.ReadOnly logits;
			/// <summary>Reliability, one per field cell.</summary>
			[ReadOnly] public NativeArray<float>.ReadOnly heat;
			public NativeArray<float2> keypoints;
			public NativeArray<float> scores;
			public NativeArray<half> descriptors;
			public NativeReference<int> count;
			public NativeList<Peak> peaks;
			public float4 content;

			private const int Bins = 4096, FieldCells = FieldWidth * FieldHeight, CellPixels = Cell * Cell, NmsRadius = 2;
			private const float DetectionThreshold = 0.05f;
			private const int BufferedRows = 3 * Cell;

			public void Execute()
			{
#if UNITY_ANDROID && !UNITY_EDITOR
				FixedString64Bytes traceName = "XFeat.Sparsify";
				using AndroidTrace trace = new(ref traceName.ElementAt(0));
#endif
				// Keep the previous and next cell rows for suppression across the center row's edges.
				NativeArray<float> map = new(BufferedRows * Width, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
				NativeArray<float> exps = new((CellPixels + 1) * FieldWidth, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
				int2 min = math.max(0, (int2)math.ceil(content.xy));
				int2 max = math.min(new int2(Width, Height), (int2)math.ceil(content.zw));
				peaks.Clear();
				float strongest = 0;
				FillRow(0, map, exps);
				for (int row = 0; row < FieldHeight; row++)
				{
					if (row + 1 < FieldHeight) FillRow(row + 1, map, exps);
					int end = math.min((row + 1) * Cell, max.y);
					for (int y = math.max(row * Cell, min.y); y < end; y++)
					{
						int start = y % BufferedRows * Width;
						for (int x = min.x; x < max.x; x++)
						{
							float probability = map[start + x];
							if (probability <= 0 || !IsLocalMaximum(map, x, y, probability)) continue;
							float score = probability * Reliability(x, y);
							if (score <= 0) continue;
							peaks.Add(new Peak { score = score, index = y * Width + x });
							strongest = math.max(strongest, score);
						}
					}
				}

				// sorting only what a histogram of the scores admits: a busy frame has many times
				// MaxKeypoints peaks, and sorting them all holds a worker the engine's own jobs need
				if (peaks.Length > MaxKeypoints * 2)
				{
					float toBin = Bins / strongest;
					NativeArray<int> histogram = new(Bins, Allocator.Temp);
					for (int i = 0; i < peaks.Length; i++) histogram[math.min(Bins - 1, (int)(peaks[i].score * toBin))]++;

					int threshold = Bins - 1;
					for (int admitted = histogram[threshold]; threshold > 0 && admitted < MaxKeypoints; admitted += histogram[--threshold]) { }

					int kept = 0;
					for (int i = 0; i < peaks.Length; i++)
						if (math.min(Bins - 1, (int)(peaks[i].score * toBin)) >= threshold)
							peaks[kept++] = peaks[i];
					peaks.Length = kept;
				}

				peaks.Sort();

				NativeArray<float> lengths = new(FieldCells, Allocator.Temp);
				Span<float> sample = stackalloc float[FeatureSet.DescriptorSize];
				int n = math.min(MaxKeypoints, peaks.Length);
				for (int k = 0; k < n; k++)
				{
					Peak p = peaks[k];
					float2 pixel = new(p.index % Width, p.index / Width);
					keypoints[k] = pixel;
					scores[k] = p.score;
					SampleDescriptor(pixel, k * FeatureSet.DescriptorSize, lengths, sample);
				}

				count.Value = n;
			}

			private void FillRow(int row, NativeArray<float> map, NativeArray<float> exps)
			{
				Span<float> largest = stackalloc float[FieldWidth];
				Span<float> sum = stackalloc float[FieldWidth];
				int start = row * FieldWidth;
				for (int x = 0; x < FieldWidth; x++)
				{
					largest[x] = logits[start + x];
					sum[x] = 0;
				}
				for (int channel = 1; channel <= CellPixels; channel++)
					for (int x = 0; x < FieldWidth; x++)
						largest[x] = math.max(largest[x], logits[channel * FieldCells + start + x]);

				for (int channel = 0; channel <= CellPixels; channel++)
				{
					for (int x = 0; x < FieldWidth; x++)
					{
						float value = math.exp(logits[channel * FieldCells + start + x] - largest[x]);
						exps[channel * FieldWidth + x] = value;
						sum[x] += value;
					}
				}

				// The final channel contributes to softmax but has no pixel.
				int output = row * Cell % BufferedRows * Width;
				for (int channel = 0; channel < CellPixels; channel++)
				{
					int offset = output + channel / Cell * Width + channel % Cell;
					for (int x = 0; x < FieldWidth; x++)
					{
						float probability = exps[channel * FieldWidth + x] / sum[x];
						map[offset + x * Cell] = probability > DetectionThreshold ? probability : 0;
					}
				}
			}

			private static bool IsLocalMaximum(NativeArray<float> keypointMap, int x, int y, float probability)
			{
				int x0 = math.max(0, x - NmsRadius), x1 = math.min(Width - 1, x + NmsRadius);
				int y0 = math.max(0, y - NmsRadius), y1 = math.min(Height - 1, y + NmsRadius);
				for (int v = y0; v <= y1; v++)
					for (int u = x0; u <= x1; u++)
						if (keypointMap[v % BufferedRows * Width + u] > probability) return false;
				return true;
			}

			// the reliability map enlarged to the image: interpolate(bilinear, align_corners=False)
			private float Reliability(int x, int y)
			{
				float fx = math.max(0, (x + 0.5f) / Cell - 0.5f), fy = math.max(0, (y + 0.5f) / Cell - 0.5f);
				int x0 = (int)fx, y0 = (int)fy;
				int x1 = math.min(x0 + 1, FieldWidth - 1), y1 = math.min(y0 + 1, FieldHeight - 1);
				float tx = fx - x0, ty = fy - y0;
				float top = math.lerp(heat[y0 * FieldWidth + x0], heat[y0 * FieldWidth + x1], tx);
				float bottom = math.lerp(heat[y1 * FieldWidth + x0], heat[y1 * FieldWidth + x1], tx);
				return math.lerp(top, bottom, ty);
			}

			// grid_sample(bilinear, zeros padding, align_corners=False) of the field's unit
			// descriptors, at XFeat's grid normalization 2x/(W-1)-1, then unit length
			private void SampleDescriptor(float2 pixel, int offset, NativeArray<float> lengths, Span<float> sample)
			{
				const int d = FeatureSet.DescriptorSize;
				float fx = pixel.x * FieldWidth / (Width - 1) - 0.5f;
				float fy = pixel.y * FieldHeight / (Height - 1) - 0.5f;
				int x0 = (int)math.floor(fx), y0 = (int)math.floor(fy);
				float tx = fx - x0, ty = fy - y0;

				int4 xs = new(x0, x0 + 1, x0, x0 + 1), ys = new(y0, y0, y0 + 1, y0 + 1);
				float4 weights = new((1 - tx) * (1 - ty), tx * (1 - ty), (1 - tx) * ty, tx * ty);
				int4 cells = default;
				float4 scales = default;
				for (int tap = 0; tap < 4; tap++)
				{
					if (xs[tap] < 0 || ys[tap] < 0 || xs[tap] >= FieldWidth || ys[tap] >= FieldHeight) continue;
					int cell = ys[tap] * FieldWidth + xs[tap];
					float length = lengths[cell];
					if (length == 0)
					{
						float squared = 0;
						for (int c = 0; c < d; c++) squared += feats[c * FieldCells + cell] * feats[c * FieldCells + cell];
						length = math.max(math.sqrt(squared), 1e-12f);
						lengths[cell] = length;
					}
					cells[tap] = cell;
					scales[tap] = weights[tap] / length;
				}

				// normalized in floats, stored in halves
				float sum = 0;
				for (int c = 0; c < d; c++)
				{
					float v = Blend(c * FieldCells, cells, scales);
					sample[c] = v;
					sum += v * v;
				}

				float inv = sum > 0 ? math.rsqrt(sum) : 0;
				for (int c = 0; c < d; c++) descriptors[offset + c] = (half)(sample[c] * inv);
			}

			private float Blend(int channelBase, int4 cells, float4 scales) =>
				feats[channelBase + cells.x] * scales.x + feats[channelBase + cells.y] * scales.y +
				feats[channelBase + cells.z] * scales.z + feats[channelBase + cells.w] * scales.w;
		}
	}

	/// <summary>
	/// LighterGlue, XFeat's LightGlue: attends over both images' keypoints and returns
	/// mutual matches above a confidence. Both images must be in the extractor's
	/// <see cref="XFeatExtractor.Width"/>×<see cref="XFeatExtractor.Height"/> pixels; the
	/// positional encoding is normalized for that size inside the network (exported with it).
	/// </summary>
	public sealed class LighterGlueMatcher : IDisposable
	{
		/// <summary>Below this many keypoints on either side there is nothing worth matching.</summary>
		public const int MinKeypoints = 16;

		// Cumulative iterator steps balanced by GPU time on Quest 3. Each table ends with
		// the imported layer count so other model sizes keep the default schedule.
		private static readonly int[] urgentGpuBatchEnds = { 60, 108, 142, 193, 243, 274, 319, 380, 410, 459 };
		private static readonly int[] gpuBatchEnds =
		{
			37, 41, 57, 67, 90, 108, 118, 134, 149, 174, 179, 199, 205, 223,
			246, 256, 272, 285, 312, 317, 335, 343, 361, 384, 395, 410, 425, 459,
		};

		private readonly Worker worker;
		private readonly CommandBuffer commands;
		private readonly int layerCount;
		private readonly FeatureInput inputA, inputB;
		private object uploadedQuery;
		private bool disposed;

		public bool IsBusy { get; private set; }

		/// <summary>Frames each match is spread over; 1 or less for all at once.</summary>
		public int FramesPerRun { get; set; }

		public LighterGlueMatcher(BackendType backend = BackendType.GPUCompute, int framesPerRun = 1)
		{
			FramesPerRun = framesPerRun;
			Model model = XFeatModels.Load("lighterglue");
			layerCount = model.layers.Count;
			worker = new Worker(model, backend);
			commands = XFeatModels.CommandsFor(backend, "LighterGlue");
			inputA = new FeatureInput(backend, "kpts0", "desc0");
			inputB = new FeatureInput(backend, "kpts1", "desc1");
		}

		/// <summary>
		/// Matches the strongest <paramref name="maxCountA"/> features of <paramref name="a"/>
		/// (all of them when 0; they are stored strongest first, so a capped set keeps its
		/// indices) against the features of <paramref name="b"/> at <paramref name="bIndices"/>.
		/// For each of those features of a: the position in bIndices of its match or -1, and
		/// the match confidence (0 when unmatched). Null when either side is too sparse, or the
		/// matcher is busy or disposed.
		/// </summary>
		/// <param name="framesPerRun">Frames this run is spread over; null for <see cref="FramesPerRun"/>.</param>
		public async Awaitable<(int[] matches, float[] confidence)> MatchAsync(
			FeatureSet a, int maxCountA, FeatureSet b, IReadOnlyList<int> bIndices, int? framesPerRun = null, object queryToken = null)
		{
			if (IsBusy || disposed || a == null || b == null) return (null, null);
			int countA = math.min(a.Count, FeatureInput.Capacity);
			if (maxCountA > 0) countA = math.min(countA, maxCountA);
			int countB = math.min(bIndices.Count, FeatureInput.Capacity);
			if (countA < MinKeypoints || countB < MinKeypoints) return (null, null);

			Tensor<float> matches = null, scores = null;
			IsBusy = true;
			try
			{
				using AndroidTrace.Latency latency = new("LighterGlue.Match latency");
				// Only a single search holds its query fixed across multiple candidate views.
				if (queryToken == null || !ReferenceEquals(uploadedQuery, queryToken))
				{
					uploadedQuery = null;
					inputA.Set(worker, a, countA);
					uploadedQuery = queryToken;
				}
				inputB.Set(worker, b, countB, bIndices);

				int frames = framesPerRun ?? FramesPerRun;
				int[] ends = commands == null ? null : frames switch
				{
					10 => urgentGpuBatchEnds,
					30 => gpuBatchEnds,
					_ => null,
				};
				await XFeatModels.ScheduleAsync(worker, commands, layerCount, frames, "LighterGlue.ScheduleBatch", ends);
				if (disposed) return (null, null);

				// Both downloads must finish before the worker can reuse its outputs, even if one fails.
				Awaitable<Tensor<float>> matchesReadback = ((Tensor<float>)worker.PeekOutput("matches0")).ReadbackAndCloneAsync();
				try
				{
					scores = await ((Tensor<float>)worker.PeekOutput("mscores0")).ReadbackAndCloneAsync();
				}
				finally
				{
					matches = await matchesReadback;
				}

				if (disposed) return (null, null);
				return ToMatches(matches, scores, countA);
			}
			finally
			{
				matches?.Dispose();
				scores?.Dispose();
				IsBusy = false;
				if (disposed) Release();
			}
		}

		/// <summary>
		/// One image's keypoints and descriptors as the network takes them. Its tensors hold
		/// any feature set and are reshaped to each run's count, so a run allocates nothing.
		/// </summary>
		private sealed class FeatureInput : IDisposable
		{
			public const int Capacity = XFeatExtractor.MaxKeypoints;
			private const int DescriptorSize = FeatureSet.DescriptorSize;

			private readonly string keypointsName, descriptorsName;
			private readonly Tensor<float> keypoints, descriptors;
			// the CPU backend copies an upload later, in a job: what it copies from must last
			private NativeArray<float> keypointValues, descriptorValues;

			public FeatureInput(BackendType backend, string keypointsName, string descriptorsName)
			{
				this.keypointsName = keypointsName;
				this.descriptorsName = descriptorsName;
				keypoints = Pinned(new TensorShape(Capacity, 2), backend);
				descriptors = Pinned(new TensorShape(Capacity, DescriptorSize), backend);
				keypointValues = new NativeArray<float>(Capacity * 2, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
				descriptorValues = new NativeArray<float>(Capacity * DescriptorSize, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
			}

			// pinned here at full size: a tensor the worker pins gets storage only as large
			// as its shape that run, too small to reshape into a larger one later
			private static Tensor<float> Pinned(TensorShape shape, BackendType backend)
			{
				Tensor<float> tensor = new(shape, data: null);
				if (backend == BackendType.GPUCompute) ComputeTensorData.Pin(tensor, clearOnInit: false);
				else CPUTensorData.Pin(tensor, clearOnInit: false);
				return tensor;
			}

			/// <summary>The first <paramref name="count"/> features, or the first count of those at <paramref name="indices"/>.</summary>
			public void Set(Worker worker, FeatureSet features, int count, IReadOnlyList<int> indices = null)
			{
				for (int i = 0; i < count; i++)
				{
					int k = indices != null ? indices[i] : i;
					float2 point = features.keypoints[k];
					keypointValues[2 * i] = point.x;
					keypointValues[2 * i + 1] = point.y;
					for (int c = 0; c < DescriptorSize; c++) descriptorValues[i * DescriptorSize + c] = features.descriptors[k * DescriptorSize + c];
				}

				keypoints.Reshape(new TensorShape(count, 2));
				descriptors.Reshape(new TensorShape(count, DescriptorSize));
				keypoints.Upload(keypointValues.GetSubArray(0, count * 2));
				descriptors.Upload(descriptorValues.GetSubArray(0, count * DescriptorSize));
				worker.SetInput(keypointsName, keypoints);
				worker.SetInput(descriptorsName, descriptors);
			}

			public void Dispose()
			{
				keypoints.Dispose();
				descriptors.Dispose();
				keypointValues.Dispose();
				descriptorValues.Dispose();
			}
		}

		private static (int[] matches, float[] confidence) ToMatches(Tensor<float> matches, Tensor<float> scores, int count)
		{
			ReadOnlySpan<float> m = matches.AsReadOnlySpan(), s = scores.AsReadOnlySpan();
			int[] result = new int[count];
			float[] confidence = new float[count];
			for (int i = 0; i < count; i++)
			{
				result[i] = (int)m[i];
				confidence[i] = s[i];
			}

			return (result, confidence);
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			// a run in flight still holds the worker, and lets go of it when it ends
			if (!IsBusy) Release();
		}

		private void Release()
		{
			worker?.Dispose();
			commands?.Release();
			inputA.Dispose();
			inputB.Dispose();
		}
	}
}
