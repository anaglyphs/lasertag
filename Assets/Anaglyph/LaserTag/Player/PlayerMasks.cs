using System.Collections.Generic;
using System.IO;
using Anaglyph.Debugging;
using Anaglyph.LaserTag.Matches;
using Anaglyph.Netcode;
using Anaglyph.XR;
using Anaglyph.XR.DepthKit.Occlusion;
using Anaglyph.XR.Input;
using Anaglyph.XR.PassthroughCamera;
using Anaglyph.XR.VisualLocalization;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;
using Publication = Anaglyph.LaserTag.Player.PlayerMaskRecording.Publication;
using RecordingState = Anaglyph.LaserTag.Player.PlayerMaskRecording.State;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>Local player silhouettes for occlusion and their stronger pixels for the shooter's bullets.</summary>
	[DefaultExecutionOrder(-200)]
	public sealed class PlayerMasks : MonoBehaviour
	{
		public static PlayerMasks Instance { get; private set; }
		public static bool ShowSegmentation;
		private const string ModelName = "custom64-camera-bilinear-3000";
		internal static PlayerMaskRecording Recording { get; private set; }
		internal static bool RecordingSupported => Application.platform == RuntimePlatform.Android &&
			(Debug.isDebugBuild || Application.identifier == "com.trev3d.lasertag.profiling");
		internal string RecordingStatus { get; private set; }
		internal event System.Action RecordingChanged = delegate { };

		private struct Request
		{
			public PlayerMask player;
			public PlayerMask.PlaneCrop crop;
			public int device, sample;
		}

		[System.Serializable]
		private struct Trial
		{
			public int completedCrops, accepted, absent, expired;
			public float meanAgeMs;
			public int aimRays, fallbackRays, neitherHitPlayer, samePlayer;
			public int addedPlayerHit, removedPlayerHit, changedPlayer;
		}

		private Trial trial;
		private bool trialChanged;
		private readonly LocalArmHistory arms = new();
		private readonly List<PlayerMask> players = new();
		private readonly List<PersonSegmenter.Device> devices = new();
		private readonly List<Request> candidates = new();
		private readonly Request[] pending = new Request[PersonSegmenter.MaxBatch];
		private readonly List<Material> planes = new();
		private readonly List<PlayerMask> targets = new();
		private ARCameraManager cameraManager;
		private HeadPoseHistory poses;
		private Camera view;
		private Shader shader;
		private PersonSegmenter model;
		private int pendingCount;
		private bool stopAfterBatch;
		private string stopReason;
		private int hitFrame = -1;
		private long lastExposure, order;
		private LensPosition? lens;
		private LensPosition preferredLens;
		private Pose lensInHead;
		private LensCalibration calibration;
		private PinholeCamera intrinsics;
		private bool suppliedPose;
		private Vector2Int imageSize;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void ResetStatics()
		{
			Instance = null;
			ShowSegmentation = false;
			Recording = null;
		}

		private void Awake() => Instance = this;

		private void Start()
		{
			cameraManager = FindFirstObjectByType<ARCameraManager>();
			poses = HeadPoseHistory.Instance;
			view = MainXRRig.Camera;
			shader = Resources.Load<Shader>("PlayerMask");
			Subscribe();
		}

		private void OnEnable()
		{
			if (didStart) Subscribe();
		}

		private void Subscribe()
		{
			preferredLens = NonDominantLens;
			Dominance.Changed += HandleDominance;
			MainXRRig.Recentered += Clear;
			NetcodeManagement.StateChanged += HandleNetworkState;
			AnaglyphDebugging.DebugModeChanged += HandleDebugMode;
			try
			{
				using AndroidTrace trace = new("PlayerMasks.Load " + ModelName);
				model = new PersonSegmenter(ModelName);
			}
			catch
			{
				enabled = false;
				throw;
			}
		}

		private void OnDisable()
		{
			Dominance.Changed -= HandleDominance;
			MainXRRig.Recentered -= Clear;
			NetcodeManagement.StateChanged -= HandleNetworkState;
			AnaglyphDebugging.DebugModeChanged -= HandleDebugMode;
			StopAndClear();
			model?.Dispose();
			model = null;
		}

		private void OnDestroy()
		{
			if (Instance == this) Instance = null;
		}

		private void HandleNetworkState(NetcodeState state)
		{
			if (state == NetcodeState.Disconnected) StopAndClear();
		}

		private static LensPosition NonDominantLens =>
			Dominance.Eye == Handedness.Left ? LensPosition.Right : LensPosition.Left;

		private void HandleDominance()
		{
			if (preferredLens == NonDominantLens) return;
			preferredLens = NonDominantLens;
			Clear();
		}

		private void OnApplicationPause(bool paused)
		{
			if (paused) StopAndClear();
		}

		private void OnApplicationFocus(bool focused)
		{
			if (AppFocus.IsLoss(focused)) StopAndClear();
		}

		private void OnApplicationQuit() => StopAndClear();

		internal void ToggleRecording()
		{
			if (Recording != null)
			{
				StopRecording();
				return;
			}
			if (!RecordingSupported || !isActiveAndEnabled || !AppFocus.IsFocused) return;
			if (PassthroughFrames.UsesCamera2(cameraManager))
			{
				SetRecordingStatus("Turn off Camera2 to record player masks");
				return;
			}
			try
			{
				string folder = Path.Combine(Application.persistentDataPath, "PlayerMaskRecordings");
				Recording = new PlayerMaskRecording(folder, ModelName, players, targets);
				SetRecordingStatus("Recording");
			}
			catch (System.Exception e) when (e is IOException or System.UnauthorizedAccessException or AndroidJavaException)
			{
				SetRecordingStatus($"Could not start recording. {e.Message}");
			}
		}

		private void SetRecordingStatus(string status)
		{
			RecordingStatus = status;
			RecordingChanged.Invoke();
		}

		private void RefreshRecording()
		{
			try
			{
				if (Recording.Refresh(HeadPoseHistory.MonotonicNs(), out string status)) SetRecordingStatus(status);
			}
			catch (System.Exception e) when (e is IOException or AndroidJavaException)
			{
				StopRecording(e.Message);
			}
		}

		private void StopRecording(string reason = null)
		{
			PlayerMaskRecording session = Recording;
			if (session == null) return;
			// Leave the last batch on the normal publication tick so stopping cannot change a shot.
			if (pendingCount > 0)
			{
				stopAfterBatch = true;
				stopReason = reason;
				return;
			}
			Recording = null;
			stopAfterBatch = false;
			reason ??= stopReason;
			stopReason = null;
			session.Dispose();
			string saved = session.Failure == null ? $"Saved {session.Name}" : $"Incomplete recording. {session.Failure}";
			SetRecordingStatus((reason == null || reason == session.Failure ? "" : reason + "\n") + saved + "\n" + session.Counts);
		}

		private void StopAndClear()
		{
			Clear();
			StopRecording();
		}

		private void Clear()
		{
			using AndroidTrace trace = new("PlayerMasks.Clear");
			if (Recording != null)
			{
				if (pendingCount > 0) CompletePredictions(true);
				Recording.SetState(RecordingState.Reset);
			}
			SaveTrial();
			DepthKitEnvironmentOcclusionFeature.ClearPlanes(view);
			planes.Clear();
			targets.Clear();
			hitFrame = -1;
			foreach (PlayerMask player in players) player.Dispose();
			players.Clear();
			arms.Clear();
			devices.Clear();
			candidates.Clear();
			System.Array.Clear(pending, 0, pendingCount);
			pendingCount = 0;
			lastExposure = 0;
			order = 0;
			lens = null;
		}

		private void Update()
		{
			using AndroidTrace update = new("PlayerMasks.Update");
			targets.Clear();
			hitFrame = -1;
			if (Recording != null) RefreshRecording();
			bool focused = AppFocus.IsFocused;
			bool aligned = focused && PlayerHeadsetStatus.LocalViewAligned;
			if (!aligned || PassthroughFrames.UsesCamera2(cameraManager))
			{
				using AndroidTrace paused = new(!focused ? "PlayerMasks.Unfocused" :
					!aligned ? "PlayerMasks.Unaligned" : "PlayerMasks.Camera2");
				update.Counter("PlayerMasks.Eligible", 0);
				if (players.Count != 0 || pendingCount != 0) Clear();
				if (Recording != null)
				{
					if (stopAfterBatch || !focused || PassthroughFrames.UsesCamera2(cameraManager)) StopRecording();
					else Recording.SetState(RecordingState.Unaligned);
				}
				return;
			}

			long now = HeadPoseHistory.MonotonicNs();
			for (int i = players.Count - 1; i >= 0; i--)
			{
				PlayerMask player = players[i];
				if (player.avatar && player.avatar.CanInteract && PlayerAvatar.OtherPlayers.Contains(player.avatar)) continue;
				for (int slot = 0; slot < pendingCount; slot++)
					if (pending[slot].player == player) pending[slot].player = null;
				player.Dispose();
				players.RemoveAt(i);
			}
			foreach (PlayerAvatar avatar in PlayerAvatar.OtherPlayers)
			{
				if (!avatar || !avatar.CanInteract) continue;
				PlayerMask player = Find(avatar);
				if (player == null)
				{
					player = new PlayerMask(avatar, shader);
					players.Add(player);
				}
				player.Record(now);
			}

			update.Counter("PlayerMasks.Eligible", players.Count);
			if (players.Count > 0) arms.Record(now);
			else arms.Clear();
			if (model.Ready) CompletePredictions(false);
			if (stopAfterBatch && pendingCount == 0) StopRecording();
			if (players.Count == 0 || model.Busy)
			{
				Recording?.SetState(players.Count == 0 ? RecordingState.NoPlayers : RecordingState.Busy);
				return;
			}
			bool mayHaveCrop = MayHavePlayerCrop(now);
			update.Counter("PlayerMasks.SkipCamera", mayHaveCrop ? 0 : 1);
			if (mayHaveCrop) Capture(now);
			else Recording?.SetState(RecordingState.Outside);
		}

		private void CompletePredictions(bool discard)
		{
			using AndroidTrace trace = new("PlayerMasks.Publish");
			model.Complete();
			long completed = HeadPoseHistory.MonotonicNs();
			for (int slot = 0; slot < pendingCount; slot++)
			{
				Request request = pending[slot];
				pending[slot] = default;
				if (discard || request.player == null)
				{
					Recording?.Prediction(model, slot, request.sample, completed, Publication.Cancelled);
					continue;
				}
				long age = completed - request.crop.time;
				bool expired = age < 0 || age > PlayerMask.LifetimeNs;
				bool foreground = model.ForegroundOnly(slot);
				PersonSegmenter.Observation result = expired || foreground ? PersonSegmenter.Observation.Rejected
					: request.player.Publish(model, slot, request.crop);
				trace.Counter("PlayerMasks.ResultAgeUs", age / 1000);
				trace.Counter("PlayerMasks.Observation", expired ? -1 : (int)result);
				if (AnaglyphDebugging.DebugMode) CountCrop(result, age, expired);
				Recording?.Prediction(model, slot, request.sample, completed, expired ? Publication.Expired :
					foreground ? Publication.LocalArm : (Publication)result);
			}
			pendingCount = 0;
		}

		private bool MayHavePlayerCrop(long now)
		{
			// A camera exposure can predate a turn out of view. Keep acquiring through that window.
			if (lastExposure > 0 && now - lastExposure <= PlayerMask.LifetimeNs) return true;

			view.transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
			Pose head = new(position, rotation);
			if (!lens.HasValue || suppliedPose)
			{
				Vector3 forward = head.forward;
				foreach (PlayerMask player in players)
					if (Vector3.Dot(player.avatar.HeadTransform.position - position, forward) > 0) return true;
				return false;
			}

			// Use the physical lens and the entire crop, with room for motion near the image edges.
			Pose camera = lensInHead.GetTransformedBy(head);
			foreach (PlayerMask player in players)
				if (player.TryProject(now, camera, intrinsics, imageSize, out _, out _, edgePaddingFraction: 0.1f)) return true;
			return false;
		}

		private PlayerMask Find(PlayerAvatar avatar)
		{
			foreach (PlayerMask player in players)
				if (player.avatar == avatar) return player;
			return null;
		}

		private void LateUpdate()
		{
			using AndroidTrace trace = new("PlayerMasks.LateUpdate");
			planes.Clear();
			long now = HeadPoseHistory.MonotonicNs();
			bool preview = ShowSegmentation && MatchReferee.State == MatchState.NotPlaying;
			foreach (PlayerMask player in players)
			{
				if (!player.avatar || !player.avatar.CanInteract) continue;
				bool shown = player.Usable(now, view.transform.position, false);
				Recording?.View(now, player, shown);
				if (!shown) continue;
				player.Draw(preview, view);
				planes.Add(player.material);
			}
			DepthKitEnvironmentOcclusionFeature.SetPlanes(view, planes);
			trace.Counter("PlayerMasks.Planes", planes.Count);
		}

		private void Capture(long now)
		{
			using AndroidTrace trace = new("PlayerMasks.Capture");
			PassthroughFrame frame;
			using (new AndroidTrace("PlayerMasks.Acquire"))
			{
				if (!PassthroughFrames.TryAcquire(cameraManager, out frame, preferredLens))
				{
					Recording?.SetState(RecordingState.NoImage);
					return;
				}
			}
			using XRCpuImage image = frame.image;
			long time = frame.timestampNs;
			trace.Counter("PlayerMasks.InputAgeUs", time > 0 ? (now - time) / 1000 : -1);
			if (time > 0 && time < lastExposure || lens.HasValue && (lens != frame.lensPosition ||
			    image.dimensions != imageSize || frame.lensInHead.HasValue != suppliedPose))
			{
				Clear();
				return;
			}
			if (time == lastExposure && candidates.Count == 0)
			{
				Recording?.SetState(RecordingState.Duplicate);
				return;
			}
			if (time <= 0 || time > now || now - time > PlayerMask.LifetimeNs ||
			    image.format != XRCpuImage.Format.AndroidYuv420_888 || image.planeCount < 3 ||
			    !poses.TryGetWorldPose(time, out Pose head))
			{
				Recording?.SetState(RecordingState.InvalidFrame);
				return;
			}
			if (frame.lensInHead.HasValue)
				lensInHead = frame.lensInHead.Value;
			else if (!lens.HasValue && !calibration.TryGet(cameraManager, image.dimensions, frame.lensPosition, out lensInHead))
			{
				Recording?.SetState(RecordingState.InvalidFrame);
				return;
			}

			Pose camera = lensInHead.GetTransformedBy(head);
			XRCameraIntrinsics k = frame.intrinsics;
			if (k.focalLength.x <= 0 || k.focalLength.y <= 0 ||
			    !float.IsFinite(k.focalLength.sqrMagnitude + k.principalPoint.sqrMagnitude))
			{
				Recording?.SetState(RecordingState.InvalidFrame);
				return;
			}
			lens = frame.lensPosition;
			imageSize = image.dimensions;
			suppliedPose = frame.lensInHead.HasValue;
			float sx = k.resolution.x > 0 ? (float)image.width / k.resolution.x : 1;
			float sy = k.resolution.y > 0 ? (float)image.height / k.resolution.y : 1;
			intrinsics = new PinholeCamera(k.focalLength.x * sx, k.focalLength.y * sy,
				k.principalPoint.x * sx, k.principalPoint.y * sy);
			devices.Clear();
			candidates.Clear();
			foreach (PlayerMask player in players)
			{
				if (player.TryProject(time, camera, intrinsics, imageSize, out PlayerMask.PlaneCrop crop,
					    out PersonSegmenter.Device device))
					candidates.Add(new Request { player = player, crop = crop, device = devices.Count });
				devices.Add(device);
			}

			// One render tick can see the same exposure as the last. Only unserved players remain eligible.
			int count = Mathf.Min(PersonSegmenter.MaxBatch, candidates.Count);
			trace.Counter("PlayerMasks.Candidates", candidates.Count);
			PersonSegmenter.Occluder left = default, right = default;
			// Controller positions share the camera's parent space, including any XR origin offset.
			if (count > 0) arms.Project(time, view.transform.parent, head, camera, intrinsics, out left, out right);
			if (Recording != null)
			{
				Recording.SetState(count == 0 ? RecordingState.NoCandidate : RecordingState.Sampling);
				Recording.Projection(time, head, camera, intrinsics, imageSize, (int)frame.lensPosition, devices, candidates.Count,
					(int)preferredLens, left, right);
			}
			if (count == 0) return;
			int priority = time > lastExposure ? NearestAim() : -1;
			for (int slot = 0; slot < count; slot++)
			{
				int index = slot == 0 && priority >= 0 ? priority : Oldest();
				Request request = candidates[index];
				candidates.RemoveAt(index);
				PlayerMask.PlaneCrop crop = request.crop;
				model.SetCrop(slot, crop.centerPixel, crop.widthPixels, crop.heightPixels, devices, request.device);
				request.player.Scheduled(time, ++order);
				pending[slot] = request;
			}
			pendingCount = count;
			lastExposure = time;
			long submitted = Recording != null ? HeadPoseHistory.MonotonicNs() : 0;
			PersonSegmenter.CameraPixels pixels = new(image);
			model.Schedule(pixels, count, left, right);
			if (Recording == null) return;
			for (int slot = 0; slot < count; slot++)
			{
				ref Request request = ref pending[slot];
				request.sample = Recording.Capture(model, pixels, slot, request.player, request.crop, submitted);
			}
		}

		private int Oldest()
		{
			int oldest = 0;
			for (int i = 1; i < candidates.Count; i++)
				if (candidates[i].player.LastOrder < candidates[oldest].player.LastOrder) oldest = i;
			return oldest;
		}

		private int NearestAim()
		{
			if (candidates.Count <= PersonSegmenter.MaxBatch) return -1;
			PlayerAvatar local = PlayerAvatar.Local;
			Ray? left = null;
			Ray? right = null;
			if (local && local.CanInteract)
			{
				left = local.LeftHandTransform.GetComponent<AvatarWeaponVisual>().Aim;
				right = local.RightHandTransform.GetComponent<AvatarWeaponVisual>().Aim;
			}
			if (!left.HasValue && !right.HasValue)
				right = new Ray(view.transform.position, view.transform.forward);

			int nearest = -1;
			float best = 0;
			for (int i = 0; i < candidates.Count; i++)
			{
				PlayerAvatar avatar = candidates[i].player.avatar;
				if (local && local.Team != 0 && avatar.Team == local.Team) continue;
				Vector3 upper = avatar.HeadTransform.position - Vector3.up * 0.29f;
				float score = Mathf.Max(Alignment(left, upper), Alignment(right, upper));
				if (score <= best) continue;
				best = score;
				nearest = i;
			}
			return nearest;
		}

		private static float Alignment(Ray? aim, Vector3 point) => aim is Ray ray
			? Vector3.Dot(ray.direction, (point - ray.origin).normalized) : 0;

		public bool PrepareHits()
		{
			if (players.Count == 0) return false;
			if (hitFrame == Time.frameCount) return targets.Count != 0;
			hitFrame = Time.frameCount;
			long now = HeadPoseHistory.MonotonicNs();
			Vector3 viewer = view.transform.position;
			foreach (PlayerMask player in players)
				if (player.avatar && player.avatar.CanInteract && player.Usable(now, viewer, true)) targets.Add(player);
			return targets.Count != 0;
		}

		public bool Replaces(Collider collider)
		{
			foreach (PlayerMask target in targets)
				if (target.avatar && target.avatar.CanInteract && collider.transform.IsChildOf(target.avatar.transform)) return true;
			return false;
		}

		public PlayerAvatar Cast(Ray ray, float distance, float radius, out RaycastHit hit)
		{
			hit = default;
			PlayerAvatar nearest = null;
			foreach (PlayerMask target in targets)
			{
				if (!target.avatar || !target.avatar.CanInteract ||
				    !target.TryHit(ray, distance, radius, out RaycastHit candidate)) continue;
				nearest = target.avatar;
				distance = candidate.distance;
				hit = candidate;
			}
			return nearest;
		}

		private void CountCrop(PersonSegmenter.Observation result, long age, bool expired)
		{
			trialChanged = true;
			trial.completedCrops++;
			trial.meanAgeMs += (age / 1_000_000f - trial.meanAgeMs) / trial.completedCrops;
			if (expired) trial.expired++;
			if (result == PersonSegmenter.Observation.Accepted) trial.accepted++;
			if (result == PersonSegmenter.Observation.Absent) trial.absent++;
		}

		public void CountFallbackRay()
		{
			trialChanged = true;
			trial.aimRays++;
			trial.fallbackRays++;
		}

		public void CompareRay(Collider ordinary, Component proposed)
		{
			trialChanged = true;
			trial.aimRays++;
			PlayerAvatar before = ordinary ? ordinary.GetComponentInParent<PlayerAvatar>() : null;
			PlayerAvatar after = proposed ? proposed.GetComponentInParent<PlayerAvatar>() : null;
			if (!before && !after) trial.neitherHitPlayer++;
			else if (!before) trial.addedPlayerHit++;
			else if (!after) trial.removedPlayerHit++;
			else if (before != after) trial.changedPlayer++;
			else trial.samePlayer++;
		}

		private void HandleDebugMode(bool enabled)
		{
			if (!enabled) SaveTrial();
		}

		private void SaveTrial()
		{
			if (!trialChanged) return;
			try
			{
				string path = Path.Combine(Application.persistentDataPath, "player-mask-trial.json");
				File.WriteAllText(path, JsonUtility.ToJson(trial, true));
				trialChanged = false;
			}
			catch (System.Exception e) when (e is IOException or System.UnauthorizedAccessException)
			{
				Debug.LogWarning($"Cannot save the player mask comparison. {e.Message}", this);
			}
		}
	}
}
