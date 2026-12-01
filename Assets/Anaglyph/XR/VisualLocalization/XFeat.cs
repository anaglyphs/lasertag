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

		public FeatureSet(int count)
		{
			Count = count;
			keypoints = new float2[count];
			scores = new float[count];
			descriptors = new half[count * DescriptorSize];
		}

		/// <summary>The descriptors widened to floats, as a network input takes them.</summary>
		public float[] DescriptorsAsFloat()
		{
			float[] result = new float[Count * DescriptorSize];
			for (int i = 0; i < result.Length; i++) result[i] = descriptors[i];
			return result;
		}

		/// <summary>The strongest <paramref name="count"/> features (they are stored strongest first).</summary>
		public FeatureSet Strongest(int count)
		{
			count = math.min(count, Count);
			FeatureSet result = new(count);
			Array.Copy(keypoints, result.keypoints, count);
			Array.Copy(scores, result.scores, count);
			Array.Copy(descriptors, result.descriptors, count * DescriptorSize);
			return result;
		}

		/// <summary>The features at <paramref name="indices"/>, in that order.</summary>
		public FeatureSet Subset(IReadOnlyList<int> indices)
		{
			FeatureSet result = new(indices.Count);
			for (int i = 0; i < indices.Count; i++)
			{
				int k = indices[i];
				result.keypoints[i] = keypoints[k];
				result.scores[i] = scores[k];
				Array.Copy(descriptors, k * DescriptorSize, result.descriptors, i * DescriptorSize, DescriptorSize);
			}

			return result;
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
		/// Schedules the worker's layers spread over <paramref name="frames"/> frames, so no
		/// one frame carries the whole network: on the GPU that keeps the dispatches from
		/// crowding out rendering, on the CPU the Burst jobs from crowding out the game.
		/// Spread by frames rather than layers per frame, since the networks differ a lot in
		/// layer count (XFeat ~50, LighterGlue ~700 mostly tiny ones). 1 or less schedules
		/// everything at once.
		///
		/// On the GPU, give <paramref name="commands"/>: left to itself the worker submits a
		/// command buffer after every layer, ~100 submissions a frame for LighterGlue. With it
		/// the layers are recorded there and submitted once per frame.
		/// </summary>
		public static async Awaitable ScheduleAsync(Worker worker, CommandBuffer commands, int layerCount, int frames)
		{
			IEnumerator layers = commands != null ? commands.ScheduleWorkerIterable(worker) : worker.ScheduleIterable();
			int perFrame = frames <= 1 ? int.MaxValue : math.max(1, (layerCount + frames - 1) / frames);
			int scheduled = 0;
			try
			{
				while (layers.MoveNext())
				{
					if (++scheduled % perFrame != 0) continue;
					Submit(commands);
					await Awaitable.NextFrameAsync();
				}
			}
			finally
			{
				// the rest, before any output is read back
				Submit(commands);
			}
		}

		/// <summary>The command buffer a GPU worker records into, or null for the CPU.</summary>
		public static CommandBuffer CommandsFor(BackendType backend, string name) =>
			backend == BackendType.GPUCompute ? new CommandBuffer { name = name } : null;

		private static void Submit(CommandBuffer commands)
		{
			if (commands == null) return;
			Graphics.ExecuteCommandBuffer(commands);
			commands.Clear();
		}
	}

	/// <summary>
	/// XFeat sparse extraction. The network (see Tools~/export_xfeat.py) runs detection
	/// and 5×5 NMS on the GPU and returns the dense score map and descriptor field; the
	/// top-K and descriptor sampling run in a Burst job, since Inference Engine's GPU TopK
	/// over every pixel cost ~40× the whole network.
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

		private readonly Worker worker;
		private readonly CommandBuffer commands;
		private readonly Tensor<float> input;
		private readonly int layerCount;

		public bool IsBusy { get; private set; }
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
			worker = new Worker(model, backend);
			commands = XFeatModels.CommandsFor(backend, "XFeat");
			input = new Tensor<float>(new TensorShape(1, 1, Height, Width));
		}

		/// <summary>Features of a <see cref="Width"/>×<see cref="Height"/> grayscale image, 0..1, row 0 on top.</summary>
		/// <param name="content">Where the camera frame lies in the image (min x, min y, max x, max y): no keypoint is taken outside it or near its edge.</param>
		public async Awaitable<FeatureSet> ExtractAsync(NativeArray<float> image, float4 content)
		{
			if (IsBusy) return null;
			IsBusy = true;
			try
			{
				input.Upload(image);
				worker.SetInput(0, input);
				await XFeatModels.ScheduleAsync(worker, commands, layerCount, FramesPerRun);

				// both requested before either is awaited, so they come back together
				Awaitable<Tensor<float>> scoreReadback = ((Tensor<float>)worker.PeekOutput("score")).ReadbackAndCloneAsync();
				Awaitable<Tensor<float>> featsReadback = ((Tensor<float>)worker.PeekOutput("feats")).ReadbackAndCloneAsync();
				using Tensor<float> score = await scoreReadback;
				using Tensor<float> feats = await featsReadback;
				return await SparsifyAsync(score, feats, content);
			}
			finally
			{
				IsBusy = false;
			}
		}

		// the tensors must outlive the job: the caller disposes them after this returns
		private static async Awaitable<FeatureSet> SparsifyAsync(Tensor<float> score, Tensor<float> feats, float4 content)
		{
			const int d = FeatureSet.DescriptorSize;
			NativeArray<float2> keypoints = new(MaxKeypoints, Allocator.Persistent);
			NativeArray<float> scores = new(MaxKeypoints, Allocator.Persistent);
			NativeArray<half> descriptors = new(MaxKeypoints * d, Allocator.Persistent);
			NativeReference<int> count = new(Allocator.Persistent);
			try
			{
				JobHandle handle = new SparsifyJob
				{
					score = score.AsReadOnlyNativeArray(),
					feats = feats.AsReadOnlyNativeArray(),
					keypoints = keypoints,
					scores = scores,
					descriptors = descriptors,
					count = count,
					content = content + new float4(PaddingMargin, PaddingMargin, -PaddingMargin, -PaddingMargin),
				}.Schedule();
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
				keypoints.Dispose();
				scores.Dispose();
				descriptors.Dispose();
				count.Dispose();
			}
		}

		public void Dispose()
		{
			input?.Dispose();
			worker?.Dispose();
			commands?.Release();
		}

		[BurstCompile]
		private struct SparsifyJob : IJob
		{
			[ReadOnly] public NativeArray<float>.ReadOnly score;
			[ReadOnly] public NativeArray<float>.ReadOnly feats;
			public NativeArray<float2> keypoints;
			public NativeArray<float> scores;
			public NativeArray<half> descriptors;
			public NativeReference<int> count;
			public float4 content;

			private struct Peak : IComparable<Peak>
			{
				public float score;
				public int index;

				// strongest first, ties to the earlier pixel
				public int CompareTo(Peak other) => other.score != score ? other.score.CompareTo(score) : index.CompareTo(other.index);
			}

			private const int Bins = 4096;

			public void Execute()
			{
				// the strongest MaxKeypoints of a few hundred thousand scores, without sorting them
				// all (tens of milliseconds on a Quest core, holding up the engine's own jobs): a
				// histogram finds the score that admits at least that many, and only those are sorted
				float max = 0;
				for (int i = 0; i < score.Length; i++)
					if (Inside(i)) max = math.max(max, score[i]);
				if (max <= 0)
				{
					count.Value = 0;
					return;
				}

				float toBin = Bins / max;
				NativeArray<int> histogram = new(Bins, Allocator.Temp);
				for (int i = 0; i < score.Length; i++)
					if (score[i] > 0 && Inside(i)) histogram[math.min(Bins - 1, (int)(score[i] * toBin))]++;

				int threshold = Bins - 1;
				for (int admitted = histogram[threshold]; threshold > 0 && admitted < MaxKeypoints; admitted += histogram[--threshold]) { }

				NativeList<Peak> peaks = new(MaxKeypoints * 2, Allocator.Temp);
				for (int i = 0; i < score.Length; i++)
					if (score[i] > 0 && Inside(i) && math.min(Bins - 1, (int)(score[i] * toBin)) >= threshold)
						peaks.Add(new Peak { score = score[i], index = i });
				peaks.Sort();

				int n = math.min(MaxKeypoints, peaks.Length);
				for (int k = 0; k < n; k++)
				{
					Peak p = peaks[k];
					float2 pixel = new(p.index % Width, p.index / Width);
					keypoints[k] = pixel;
					scores[k] = p.score;
					SampleDescriptor(pixel, k * FeatureSet.DescriptorSize);
				}

				count.Value = n;
			}

			private bool Inside(int i)
			{
				float x = i % Width, y = i / Width;
				return x >= content.x && y >= content.y && x < content.z && y < content.w;
			}

			// grid_sample(bilinear, zeros padding, align_corners=False) at XFeat's grid
			// normalization 2x/(W-1)-1, then unit length
			private void SampleDescriptor(float2 pixel, int offset)
			{
				const int d = FeatureSet.DescriptorSize, plane = FieldWidth * FieldHeight;
				float fx = pixel.x * FieldWidth / (Width - 1) - 0.5f;
				float fy = pixel.y * FieldHeight / (Height - 1) - 0.5f;
				int x0 = (int)math.floor(fx), y0 = (int)math.floor(fy);
				float tx = fx - x0, ty = fy - y0;

				// normalized in floats, stored in halves
				float sum = 0;
				for (int c = 0; c < d; c++)
				{
					float v = Sample(c * plane, x0, y0, tx, ty);
					sum += v * v;
				}

				float inv = sum > 0 ? math.rsqrt(sum) : 0;
				for (int c = 0; c < d; c++) descriptors[offset + c] = (half)(Sample(c * plane, x0, y0, tx, ty) * inv);
			}

			private float Sample(int b, int x0, int y0, float tx, float ty) =>
				Tap(b, x0, y0) * (1 - tx) * (1 - ty) + Tap(b, x0 + 1, y0) * tx * (1 - ty) +
				Tap(b, x0, y0 + 1) * (1 - tx) * ty + Tap(b, x0 + 1, y0 + 1) * tx * ty;

			private float Tap(int planeBase, int x, int y) =>
				x < 0 || y < 0 || x >= FieldWidth || y >= FieldHeight ? 0 : feats[planeBase + y * FieldWidth + x];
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

		private readonly Worker worker;
		private readonly CommandBuffer commands;
		private readonly int layerCount;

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
		}

		/// <summary>
		/// For every feature of <paramref name="a"/>, the index of its match in
		/// <paramref name="b"/> or -1, and the match confidence (0 when unmatched).
		/// Null when either side is too sparse, or the matcher is busy.
		/// </summary>
		/// <param name="framesPerRun">Frames this run is spread over; null for <see cref="FramesPerRun"/>.</param>
		public async Awaitable<(int[] matches, float[] confidence)> MatchAsync(FeatureSet a, FeatureSet b, int? framesPerRun = null)
		{
			if (IsBusy || a == null || b == null || a.Count < MinKeypoints || b.Count < MinKeypoints) return (null, null);
			IsBusy = true;
			try
			{
				using Tensor<float> kpts0 = new(new TensorShape(a.Count, 2), Flatten(a.keypoints));
				using Tensor<float> desc0 = new(new TensorShape(a.Count, FeatureSet.DescriptorSize), a.DescriptorsAsFloat());
				using Tensor<float> kpts1 = new(new TensorShape(b.Count, 2), Flatten(b.keypoints));
				using Tensor<float> desc1 = new(new TensorShape(b.Count, FeatureSet.DescriptorSize), b.DescriptorsAsFloat());

				worker.SetInput("kpts0", kpts0);
				worker.SetInput("desc0", desc0);
				worker.SetInput("kpts1", kpts1);
				worker.SetInput("desc1", desc1);
				await XFeatModels.ScheduleAsync(worker, commands, layerCount, framesPerRun ?? FramesPerRun);

				// both requested before either is awaited, so they come back together
				Awaitable<Tensor<float>> matchesReadback = ((Tensor<float>)worker.PeekOutput("matches0")).ReadbackAndCloneAsync();
				Awaitable<Tensor<float>> scoresReadback = ((Tensor<float>)worker.PeekOutput("mscores0")).ReadbackAndCloneAsync();
				using Tensor<float> matches = await matchesReadback;
				using Tensor<float> scores = await scoresReadback;

				return ToMatches(matches, scores, a.Count);
			}
			finally
			{
				IsBusy = false;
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

		private static float[] Flatten(float2[] points)
		{
			float[] flat = new float[points.Length * 2];
			for (int i = 0; i < points.Length; i++)
			{
				flat[2 * i] = points[i].x;
				flat[2 * i + 1] = points[i].y;
			}

			return flat;
		}

		public void Dispose()
		{
			worker?.Dispose();
			commands?.Release();
		}
	}
}
