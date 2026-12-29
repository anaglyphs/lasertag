using System;
using System.Collections.Generic;
using System.Threading;
using Anaglyph.XR.PassthroughCamera;
using Unity.InferenceEngine;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.XR.ARFoundation;

namespace Anaglyph.XR.VisualLocalization
{
	/// <summary>
	/// The camera and the networks, which mapping, queries and localization all take turns on.
	/// One capture-and-extract at a time (they share the image buffer), and one LighterGlue run
	/// at a time. GPU mapping and matching take turns on the GPU.
	/// </summary>
	public sealed class InferenceQueue : IDisposable
	{
		[Serializable]
		public sealed class Settings
		{
			[Tooltip("Where XFeat runs: GPUCompute, or CPU (Burst jobs on worker threads) to leave the GPU to rendering")]
			public BackendType extractorBackend = BackendType.CPU;
			[Tooltip("Use a separate GPU worker for background keyframes on Quest. Queries and urgent extraction stay on CPU.")]
			public bool questGpuMapping;
			[Tooltip("Where LighterGlue runs. CPU measured 16 ms at 512 points a side on an M-series Mac (GPU 9 ms); expect several times that on Quest, on worker threads")]
			public BackendType matcherBackend = BackendType.GPUCompute;
			[Tooltip("Frames per background XFeat extraction. 12 balances batches by layer cost.")]
			public int framesPerRun = 12;
			[Tooltip("Frames each XFeat extraction is spread over while the headset is waiting on an alignment (relocalizing, joining): latency matters more then")]
			public int urgentFramesPerRun = 2;
			[Tooltip("Frames per urgent CPU extraction on Quest. 8 balances the heavy convolutions across frames.")]
			public int questUrgentFramesPerRun = 8;
			[Tooltip("Frames each LighterGlue match is spread over outside urgent alignments. It is ~460 layers and the heaviest network; spreading it thin keeps background queries out of the frame time")]
			public int matcherFramesPerRun = 30;
			[Tooltip("Frames each LighterGlue match is spread over while something waits on it (a relocalization, a joiner's query): its ~460 layers in a couple of frames stall them, both in dispatching on this thread and on the GPU")]
			public int urgentMatcherFramesPerRun = 10;
			[Tooltip("Keyframes scored per frame when retrieving the views a query might share, each a few million multiply-adds on a worker thread; without a camera to narrow it, a query is scored against the whole map")]
			public int retrievalCandidatesPerFrame = VisualMap.DefaultCandidatesPerFrame;
			[Tooltip("Keyframes scored per frame while something waits on the result (a relocalization, a joiner's query): the whole map in a second or so, each slice holding every worker for a few milliseconds")]
			public int urgentRetrievalCandidatesPerFrame = 8;
		}

		private readonly UnityEngine.Object owner;
		private readonly Settings settings;
		private ARCameraManager cameraManager;
		private PassthroughCapture capture;
		private XFeatExtractor extractor;
		private XFeatExtractor mappingExtractor;
		private int waitingExtractors;
		private LighterGlueMatcher matcher;
		private long? lastFrameTimestampNs;
		private bool questCpu, matcherBusy, waitingForGpu;

		public InferenceQueue(UnityEngine.Object owner, Settings settings)
		{
			this.owner = owner;
			this.settings = settings;
		}

		public bool IsAvailable => capture != null;

		private const float CameraProbeSeconds = 1f;
		private bool cameraDelivered;
		private float nextCameraProbe;
		private const float CameraStallSeconds = 3f;
		private float failureBegan, lastFailure = float.NegativeInfinity;
		private float lastUsableImageTime = float.NegativeInfinity;
		private float exposureChangedAt;
		private long? exposureTimestamp;
		private bool trackingReady = true;
		public bool TrackingReady
		{
			get => trackingReady;
			set
			{
				trackingReady = value;
				if (value) return;
				ForgetImage();
				lastFailure = float.NegativeInfinity;
				lastFrameTimestampNs = null;
				LastFrameBlurred = false;
			}
		}
		public bool CameraStalled { get; private set; }
		public bool LastFrameBlurred { get; private set; }

		private void NoteFrameFailure()
		{
			float now = Time.unscaledTime;
			// Idle cameras get no requests. Count only consecutive unsuccessful attempts.
			if (now - lastFailure > CameraStallSeconds || lastUsableImageTime >= lastFailure) failureBegan = now;
			lastFailure = now;
			if (now - failureBegan >= CameraStallSeconds) CameraStalled = true;
		}

		private bool FrozenExposure(long timestampNs)
		{
			if (timestampNs == exposureTimestamp) return Time.unscaledTime - exposureChangedAt >= CameraProbeSeconds;
			exposureTimestamp = timestampNs;
			exposureChangedAt = Time.unscaledTime;
			return false;
		}

		/// <summary>
		/// The camera has handed out an image. False for good on a headset whose camera apps
		/// can't read (Quest 2, Quest Pro), and until the camera permission is given elsewhere.
		/// </summary>
		public bool CameraDelivers
		{
			get
			{
				if (cameraDelivered || capture == null || !TrackingReady || !AppFocus.IsFocused || Time.unscaledTime < nextCameraProbe)
					return cameraDelivered;
				nextCameraProbe = Time.unscaledTime + CameraProbeSeconds;
				return cameraDelivered = capture.CanAcquireImage();
			}
		}
		public bool ExtractorBusy { get; private set; }
		private bool MatchingOnGpu => waitingForGpu || settings.matcherBackend != BackendType.CPU && matcher.IsBusy;
		internal bool CanStartMapping => IsAvailable && TrackingReady && !Urgent && !HoldCapture && !ExtractorBusy && waitingExtractors == 0 &&
			(mappingExtractor == null || !mappingExtractor.IsBusy && !MatchingOnGpu);

		/// <summary>The frame last captured. Whoever holds the extractor may read it; the buffer is reused.</summary>
		public CapturedImage Image { get; private set; }
		internal float ImageTime { get; private set; } = float.NegativeInfinity;
		internal void ForgetImage() => ImageTime = float.NegativeInfinity;

		private int UrgentFrames => questCpu ? settings.questUrgentFramesPerRun : settings.urgentFramesPerRun;
		// A place probe can finish after a session has started aligning.
		public bool Aligning { get; set; }
		public bool Probing { get; set; }
		public bool Urgent => Aligning || Probing;

		/// <summary>Opens the camera and loads the networks. False when they couldn't be.</summary>
		public bool TryStart(ARCameraManager cameraManager)
		{
			this.cameraManager = cameraManager;
			cameraManager.frameReceived += OnFrameReceived;
			capture = new PassthroughCapture(cameraManager);
			Image = new CapturedImage();
			try
			{
				questCpu = settings.extractorBackend == BackendType.CPU && IsQuestCamera();
				extractor = new XFeatExtractor(settings.extractorBackend, settings.framesPerRun);
				matcher = new LighterGlueMatcher(settings.matcherBackend, settings.matcherFramesPerRun);
				if (settings.questGpuMapping && questCpu && SystemInfo.supportsComputeShaders && SystemInfo.supportsAsyncGPUReadback)
					WarmMappingAsync().RunUntilCancelled();
				Debug.Log($"[{nameof(VisualLocalizer)}] XFeat on {settings.extractorBackend} over {settings.framesPerRun} frames ({UrgentFrames} when urgent), LighterGlue on {settings.matcherBackend} over {settings.matcherFramesPerRun} ({settings.urgentMatcherFramesPerRun} when urgent)");
				return true;
			}
			catch (Exception e)
			{
				Debug.LogException(e, owner);
				Dispose();
				return false;
			}
		}

		private bool IsQuestCamera()
		{
			if (Application.platform != RuntimePlatform.Android) return false;
			if (MetaPassthroughCamera.IsActive(cameraManager)) return true;
			if (!PassthroughFrames.UsesCamera2(cameraManager)) return false;
			string model = SystemInfo.deviceModel;
			return model.EndsWith("Quest 3", StringComparison.OrdinalIgnoreCase) || model.EndsWith("Quest 3S", StringComparison.OrdinalIgnoreCase);
		}

		private async Awaitable WarmMappingAsync()
		{
			try
			{
				mappingExtractor = new XFeatExtractor(BackendType.GPUCompute, settings.framesPerRun);
				await mappingExtractor.WarmUpAsync();
				if (IsAvailable) Debug.Log($"[{nameof(VisualLocalizer)}] GPU XFeat ready for background mapping");
			}
			catch (Exception error)
			{
				DisableGpuMapping(error);
			}
		}

		private void DisableGpuMapping(Exception error)
		{
			mappingExtractor?.Dispose();
			mappingExtractor = null;
			if (IsAvailable) Debug.LogWarning($"GPU XFeat unavailable, continuing mapping on CPU. {error}", owner);
		}

		private void OnFrameReceived(ARCameraFrameEventArgs args) => lastFrameTimestampNs = args.timestampNs;

		public void Dispose()
		{
			if (cameraManager) cameraManager.frameReceived -= OnFrameReceived;
			capture?.Dispose();
			capture = null;
			// The CPU upload job can still be reading the captured pixels.
			if (!ExtractorBusy) Image?.Dispose();
			extractor?.Dispose();
			mappingExtractor?.Dispose();
			matcher?.Dispose();
		}

		/// <summary>The current frame into <see cref="Image"/>; hold the extractor first. False when there is none, or the head turns faster than <paramref name="maxAngularSpeed"/>.</summary>
		// an unfocused headset is off the head or behind the system menu: nothing it sees is worth the networks' time
		public bool TryCapture(float maxAngularSpeed)
		{
			ForgetImage();
			return TrackingReady && !HoldCapture && AppFocus.IsFocused && capture.TryCapture(Image, lastFrameTimestampNs, maxAngularSpeed);
		}

		internal FrameAcquisition AcquireFrame(CapturedImage into, float maxAngularSpeed, out PassthroughCapture.Exposure exposure)
		{
			// Acquisition writes the pose even when the frame is rejected before conversion.
			if (into == Image) ForgetImage();
			exposure = default;
			into.angularSpeed = 0;
			LastFrameBlurred = false;
			if (!TrackingReady || HoldCapture || !AppFocus.IsFocused) return FrameAcquisition.NoFrame;
			FrameAcquisition result = capture.Acquire(into, lastFrameTimestampNs, maxAngularSpeed, out exposure);
			// A provider can keep returning its last image, even one taken during a turn.
			if ((result is FrameAcquisition.Captured or FrameAcquisition.Blurred) && FrozenExposure(into.timestampNs))
			{
				if (result == FrameAcquisition.Captured) exposure.Dispose();
				exposure = default;
				result = FrameAcquisition.NoFrame;
			}
			if (result == FrameAcquisition.Captured) return result;
			if (result == FrameAcquisition.Blurred)
			{
				LastFrameBlurred = true;
				lastFailure = float.NegativeInfinity;
			}
			else NoteFrameFailure();
			return result;
		}

		internal bool TrySchedulePixels(PassthroughCapture.Exposure exposure, CapturedImage into)
		{
			if (!capture.TrySchedulePixels(exposure, into))
			{
				NoteFrameFailure();
				return false;
			}
			cameraDelivered = true;
			CameraStalled = false;
			lastUsableImageTime = Time.unscaledTime;
			if (into == Image) ImageTime = lastUsableImageTime;
			return true;
		}

		internal async Awaitable FinishPixelsAsync(CancellationToken cancellation)
		{
			try
			{
				await capture.FinishPixelsAsync(cancellation);
			}
			catch
			{
				ForgetImage();
				throw;
			}
		}

		/// <summary>No frame is taken while this is set: the head is somewhere its image doesn't show yet.</summary>
		public bool HoldCapture { get; set; }

		/// <summary>Waits a turn on the extractor. False when the owner was destroyed meanwhile.</summary>
		public async Awaitable<bool> AcquireExtractor()
		{
			waitingExtractors++;
			try
			{
				while (ExtractorBusy)
				{
					await Awaitable.NextFrameAsync();
					if (!owner || !IsAvailable) return false;
				}
			}
			finally
			{
				waitingExtractors--;
			}

			if (!IsAvailable) return false;
			ExtractorBusy = true;
			return true;
		}

		public void ReleaseExtractor()
		{
			ExtractorBusy = false;
			if (!IsAvailable) Image?.Dispose();
		}

		/// <summary>Waits a turn on the matcher. False when the owner was destroyed meanwhile.</summary>
		public async Awaitable<bool> AcquireMatcher()
		{
			while (matcherBusy)
			{
				await Awaitable.NextFrameAsync();
				if (!owner || !IsAvailable) return false;
			}

			if (!IsAvailable) return false;
			matcherBusy = true;
			return true;
		}

		public void ReleaseMatcher() => matcherBusy = false;

		public Awaitable<FeatureSet> ExtractAsync(NativeArray<float> image, float4 content)
		{
			extractor.FramesPerRun = Urgent ? UrgentFrames : settings.framesPerRun;
			return extractor.ExtractAsync(image, content);
		}

		internal async Awaitable<FeatureSet> ExtractMappingAsync(NativeArray<float> image, float4 content)
		{
			// A query can arrive while the camera image is being resized.
			if (Urgent || waitingExtractors != 0) return null;
			if (mappingExtractor == null) return await ExtractAsync(image, content);
			if (MatchingOnGpu) return null;

			try
			{
				return await mappingExtractor.ExtractAsync(image, content);
			}
			catch (Exception error)
			{
				DisableGpuMapping(error);
				return null;
			}
		}

		// matching and retrieval take their pace per call: a query something waits on is urgent
		// whatever this headset's state
		public async Awaitable<(int[] matches, float[] confidence)> MatchAsync(FeatureSet a, FeatureSet b, IReadOnlyList<int> bIndices, bool urgent, object queryToken)
		{
			if (settings.matcherBackend != BackendType.CPU && mappingExtractor is { IsGpuBusy: true })
			{
				using AndroidTrace.Latency latency = new("LighterGlue.WaitForXFeat latency");
				waitingForGpu = true;
				try
				{
					while (mappingExtractor is { IsGpuBusy: true })
					{
						await Awaitable.NextFrameAsync();
						if (!owner || !IsAvailable) return (null, null);
					}
				}
				finally
				{
					waitingForGpu = false;
				}
			}

			return await matcher.MatchAsync(a, 0, b, bIndices, urgent ? settings.urgentMatcherFramesPerRun : settings.matcherFramesPerRun, queryToken: queryToken);
		}

		public int RetrievalCandidatesPerFrame(bool urgent) => urgent ? settings.urgentRetrievalCandidatesPerFrame : settings.retrievalCandidatesPerFrame;
	}
}
