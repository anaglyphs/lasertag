using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Anaglyph.LaserTag.Weapons;
using Anaglyph.LaserTag.Weapons.Bullets;
using Anaglyph.Netcode;
using Anaglyph.Netcode.SyncVariables;
using Anaglyph.XR;
using Anaglyph.XR.VisualLocalization;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>One observer's synchronized camera crops, inferences, live mask usage and projectile paths.</summary>
	internal sealed class PlayerMaskRecording : IDisposable
	{
		private const int InputPixels = PersonSegmenter.InputSize * PersonSegmenter.InputSize;
		private const int ContextSide = 192;
		private const float ContextScale = 1.25f;
		private const long ContextInterval = 250_000_000;

		private enum Kind : byte
		{
			Session = 1, Projection, Crop, Prediction, View, State, Shot, Segment, ShotEnd, Damage, End
		}

		public enum State : byte
		{
			Sampling, Unaligned, NoPlayers, Busy, Outside, NoImage, Duplicate, InvalidFrame, NoCandidate, Reset
		}

		public enum Publication : byte { Rejected, Absent, Accepted, Expired, Cancelled, LocalArm }

		private readonly MaskRecordingFile file;
		private readonly Dictionary<ulong, int> tracks = new();
		private readonly Dictionary<int, long> lastContext = new();
		private readonly Dictionary<(ulong, ushort), int> shots = new();
		private readonly List<PlayerMask> players, targets;
		private readonly long start;
		private NativeArray<byte> rgb, context, mask;
		private NativeArray<half> scores;
		private State? state;
		private long nextSpaceCheck, nextUpdate, lastInput;
		private int inputs, contexts, predictions, launches;
		private long bytes;

		public string Failure => file.Failure;
		public string Name => file.Name;
		public string Counts => $"Crops {inputs:N0} · Wide {contexts:N0} · Shots {launches:N0} · {bytes / 1_000_000f:N1} MB";

		public PlayerMaskRecording(string folder, string model, List<PlayerMask> players, List<PlayerMask> targets)
		{
			this.players = players;
			this.targets = targets;
			Directory.CreateDirectory(folder);
			CheckSpace();
			string name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}.ltmask";
			file = new MaskRecordingFile(Path.Combine(folder, name));
			start = HeadPoseHistory.MonotonicNs();
			rgb = new NativeArray<byte>(InputPixels * 3, Allocator.Persistent);
			context = new NativeArray<byte>(ContextSide * ContextSide * 3, Allocator.Persistent);
			mask = new NativeArray<byte>(PersonSegmenter.Size * PersonSegmenter.Size / 8, Allocator.Persistent);
			scores = new NativeArray<half>(InputPixels, Allocator.Persistent);

			BinaryWriter w = file.Begin((byte)Kind.Session, start);
			w.Write(0x534D544C); // LTMS
			w.Write(2);
			w.Write(NetcodeManagement.GameVersion);
			w.Write(Application.buildGUID);
			w.Write(model);
			w.Write(PersonSegmenter.InputSize);
			w.Write(PersonSegmenter.Size);
			w.Write(ContextSide);
			w.Write(ContextScale);
			w.Write(ContextInterval);
			file.End();
		}

		private void CheckSpace()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			using AndroidJavaObject directory = new("java.io.File", Application.persistentDataPath);
			if (directory.Call<long>("getUsableSpace") < 1024L * 1024 * 1024)
				throw new IOException("Less than 1 GB free");
#endif
			nextSpaceCheck = bytes + 32 * 1024 * 1024;
		}

		public bool Refresh(long now, out string status)
		{
			status = null;
			if (Failure != null) throw new IOException(Failure);
			if (now < nextUpdate) return false;
			nextUpdate = now + 500_000_000;
			file.FlushIfDue(now);
			bytes = file.Bytes;
			if (bytes >= nextSpaceCheck) CheckSpace();
			TimeSpan elapsed = TimeSpan.FromTicks((now - start) / 100);
			string waiting = state switch
			{
				State.Unaligned => "Waiting for alignment",
				State.NoPlayers => "Waiting for players",
				State.Outside or State.NoCandidate => "No player in range",
				_ when now - Math.Max(start, lastInput) > 2_000_000_000 => "No recent camera crops",
				_ => "Recording"
			};
			status = $"{waiting} · {elapsed:hh\\:mm\\:ss}\n{Counts}";
			return true;
		}

		private int Track(ulong owner)
		{
			if (owner == SyncBus.LocalClientId) return 0;
			if (!tracks.TryGetValue(owner, out int track))
				tracks.Add(owner, track = tracks.Count + 1);
			return track;
		}

		public void SetState(State next)
		{
			if (next == state && next != State.Reset) return;
			if (next == State.Reset) lastContext.Clear();
			state = next;
			BinaryWriter w = file.Begin((byte)Kind.State, HeadPoseHistory.MonotonicNs());
			w.Write((byte)next);
			file.End();
		}

		public void Projection(long exposure, Pose camera, PinholeCamera lens, Vector2Int size,
			int cameraIndex, List<PersonSegmenter.Device> devices, int candidates, int preferredLens,
			PersonSegmenter.Occluder left, PersonSegmenter.Occluder right)
		{
			BinaryWriter w = file.Begin((byte)Kind.Projection, HeadPoseHistory.MonotonicNs());
			w.Write(exposure);
			w.Write(size.x);
			w.Write(size.y);
			w.Write(cameraIndex);
			Write(w, camera.position);
			Write(w, camera.rotation.x, camera.rotation.y);
			Write(w, camera.rotation.z, camera.rotation.w);
			Write(w, lens.fx, lens.fy);
			Write(w, lens.cx, lens.cy);
			w.Write(candidates);
			w.Write(devices.Count);
			for (int i = 0; i < devices.Count; i++)
			{
				PersonSegmenter.Device device = devices[i];
				w.Write(Track(players[i].avatar.OwnerClientId));
				Write(w, device.pixel.x, device.pixel.y);
				Write(w, device.down.x, device.down.y);
				w.Write(device.depth);
				w.Write(device.handheld);
			}
			w.Write(preferredLens);
			Write(w, left);
			Write(w, right);
			file.End();
		}

		public int Capture(PersonSegmenter model, in PersonSegmenter.CameraPixels image, int slot, PlayerMask player,
			PlayerMask.PlaneCrop crop, long submitted)
		{
			if (crop.time < start) return 0;
			int track = Track(player.avatar.OwnerClientId);
			bool wide = !lastContext.TryGetValue(track, out long previous) || crop.time - previous >= ContextInterval;
			model.CopyRgb(slot, rgb);
			if (wide)
			{
				model.CopyContext(image, slot, ContextSide, ContextScale, context);
				lastContext[track] = crop.time;
				contexts++;
			}

			lastInput = submitted;
			BinaryWriter w = file.Begin((byte)Kind.Crop, submitted);
			w.Write(++inputs);
			w.Write(track);
			w.Write(crop.time);
			w.Write(slot);
			Write(w, crop.centerPixel.x, crop.centerPixel.y);
			Write(w, crop.widthPixels.x, crop.widthPixels.y);
			Write(w, crop.heightPixels.x, crop.heightPixels.y);
			Write(w, crop.offset);
			Write(w, crop.right);
			Write(w, crop.down);
			Write(w, crop.normal);
			w.Write(wide);
			w.Write(rgb.AsReadOnlySpan());
			w.Write(MemoryMarshal.AsBytes(model.DeviceMaps(slot)));
			if (wide) w.Write(context.AsReadOnlySpan());
			file.End();
			return inputs;
		}

		public void Prediction(PersonSegmenter model, int slot, int sample, long completed, Publication publication)
		{
			if (sample == 0) return;
			PersonSegmenter.Observation observation = model.CopyPrediction(slot, scores, mask,
				out float presence, out float quality);
			BinaryWriter w = file.Begin((byte)Kind.Prediction, completed);
			w.Write(sample);
			w.Write((byte)observation);
			w.Write((byte)publication);
			w.Write(presence);
			w.Write(quality);
			w.Write(MemoryMarshal.AsBytes(scores.AsReadOnlySpan()));
			if (observation == PersonSegmenter.Observation.Accepted) w.Write(mask.AsReadOnlySpan());
			file.End();
			predictions++;
		}

		public void View(long now, PlayerMask player, bool shown)
		{
			BinaryWriter w = file.Begin((byte)Kind.View, now);
			w.Write(Time.frameCount);
			WritePlayer(w, player, shown);
			file.End();
		}

		private void WritePlayer(BinaryWriter w, PlayerMask player, bool used)
		{
			PlayerAvatar avatar = player.avatar;
			w.Write(avatar ? Track(avatar.OwnerClientId) : -1);
			w.Write(player.MaskTime);
			Write(w, avatar ? avatar.HeadTransform.position : Vector3.zero);
			w.Write((byte)player.Mode);
			w.Write(used && avatar && avatar.CanInteract);
		}

		public void Launch(Bullet bullet, float radius)
		{
			Bullet.ShotData shot = bullet.Shot;
			shots[(bullet.OwnerClientId, bullet.ShotId)] = ++launches;
			BinaryWriter w = file.Begin((byte)Kind.Shot, HeadPoseHistory.MonotonicNs());
			w.Write(launches);
			w.Write(Track(bullet.OwnerClientId));
			w.Write(bullet.ShotId);
			w.Write(bullet.PrefabIndex);
			w.Write(shot.groupId);
			w.Write(shot.groupSize);
			w.Write(shot.hitsShooter);
			w.Write(shot.fromBot);
			w.Write(shot.serverTimeShot);
			Write(w, shot.ray.origin);
			Write(w, shot.ray.direction);
			w.Write(bullet.MetersPerSecond);
			w.Write(radius);
			file.End();
		}

		public void Segment(Bullet bullet, Ray ray, float length, float limit, bool usingMasks,
			Component hit, RaycastHit contact)
		{
			if (!shots.TryGetValue((bullet.OwnerClientId, bullet.ShotId), out int shot)) return;
			PlayerAvatar player = hit ? hit.GetComponentInParent<PlayerAvatar>() : null;
			BinaryWriter w = file.Begin((byte)Kind.Segment, HeadPoseHistory.MonotonicNs());
			w.Write(shot);
			w.Write(Time.frameCount);
			Write(w, ray.origin);
			Write(w, ray.direction);
			w.Write(length);
			w.Write(limit);
			w.Write((byte)(hit is PlayerAvatar ? 3 : player ? 2 : hit ? 1 : 0));
			w.Write(player ? Track(player.OwnerClientId) : -1);
			w.Write(hit ? contact.distance : length);
			Write(w, hit ? contact.point : ray.GetPoint(length));
			w.Write(usingMasks);
			// A mask follows the head between exposure and collision, including on a miss.
			w.Write(players.Count);
			foreach (PlayerMask candidate in players)
				WritePlayer(w, candidate, usingMasks && targets.Contains(candidate));
			file.End();
		}

		public void EndShot(Bullet bullet, Vector3 point, bool collided)
		{
			if (!shots.TryGetValue((bullet.OwnerClientId, bullet.ShotId), out int shot)) return;
			BinaryWriter w = file.Begin((byte)Kind.ShotEnd, HeadPoseHistory.MonotonicNs());
			w.Write(shot);
			Write(w, point);
			w.Write(collided);
			file.End();
		}

		public void Damage(PlayerAvatar player, ProjectileHit hit)
		{
			if (hit.direction == Vector3.zero) return;
			ulong owner = hit.damage.playerID;
			if (owner == ProjectileHit.BotId && SyncBus.Active) owner = SyncBus.Current.OwnerClientId;
			if (!shots.TryGetValue((owner, hit.shotId), out int shot)) return;
			BinaryWriter w = file.Begin((byte)Kind.Damage, HeadPoseHistory.MonotonicNs());
			w.Write(shot);
			w.Write(Track(player.OwnerClientId));
			Write(w, hit.position);
			w.Write(hit.damage.damage);
			file.End();
		}

		private static void Write(BinaryWriter w, PersonSegmenter.Occluder region)
		{
			Write(w, region.start.x, region.start.y);
			Write(w, region.end.x, region.end.y);
			w.Write(region.radius);
		}

		private static void Write(BinaryWriter w, Vector3 value)
		{
			w.Write(value.x);
			w.Write(value.y);
			w.Write(value.z);
		}

		private static void Write(BinaryWriter w, float x, float y)
		{
			w.Write(x);
			w.Write(y);
		}

		public void Dispose()
		{
			BinaryWriter w = file.Begin((byte)Kind.End, HeadPoseHistory.MonotonicNs());
			w.Write(inputs);
			w.Write(contexts);
			w.Write(predictions);
			w.Write(launches);
			file.End();
			bytes = file.Bytes;
			file.Dispose();
			rgb.Dispose();
			context.Dispose();
			mask.Dispose();
			scores.Dispose();
		}
	}
}
