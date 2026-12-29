using System;
using Anaglyph.XR.VisualLocalization;
using UnityEngine;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>The visible part of a remote player on a plane through their tracked head.</summary>
	public sealed class PlayerMask : IDisposable
	{
		public const long LifetimeNs = 150_000_000;
		private const float Height = 1.75f;

		public readonly PlayerAvatar avatar;
		public readonly Material material;
		private readonly Texture2D texture;
		private readonly byte[] damage = new byte[PersonSegmenter.MaskBytes];
		private readonly (long time, Pose pose)[] history = new (long, Pose)[32];
		private int samples;
		private PlaneCrop crop;
		private Vector2 centroid;
		private long lastJump;
		public long LastExposure { get; private set; }
		public long LastOrder { get; private set; }
		internal enum HitMode : byte { Collider, Mask, Suspended }
		internal HitMode Mode => hitMode;
		internal long MaskTime => crop.time;
		private HitMode hitMode;

		public struct PlaneCrop
		{
			public long time;
			public Vector3 offset, right, down, normal;
			public Vector2 centerPixel, widthPixels, heightPixels;
		}

		private Vector3 Center => avatar.HeadTransform.position + crop.offset;

		public PlayerMask(PlayerAvatar avatar, Shader shader)
		{
			this.avatar = avatar;
			const int size = PersonSegmenter.Size;
			texture = new Texture2D(size, size, TextureFormat.R8, false, true)
			{
				filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
			};
			material = new Material(shader) { mainTexture = texture };
		}

		public void Dispose()
		{
			UnityEngine.Object.Destroy(material);
			UnityEngine.Object.Destroy(texture);
		}

		public void Record(long now)
		{
			avatar.HeadTransform.GetPositionAndRotation(out Vector3 head, out Quaternion rotation);
			bool valid = float.IsFinite(head.sqrMagnitude);
			if (!valid || samples > 0 && (head - history[(samples - 1) % history.Length].pose.position).sqrMagnitude > 0.6f * 0.6f)
			{
				lastJump = now;
				samples = 0;
				crop = default;
				hitMode = HitMode.Collider;
				if (!valid) return;
			}
			history[samples++ % history.Length] = (now, new Pose(head, rotation));
		}

		internal bool TryPoseAt(long time, out Pose pose, bool includeRotation = true)
		{
			pose = default;
			for (int i = 1; i <= Mathf.Min(history.Length, samples); i++)
			{
				(long t, Pose p) = history[(samples - i) % history.Length];
				if (t > time) continue;
				pose = p;
				if (i > 1)
				{
					(long next, Pose q) = history[(samples - i + 1) % history.Length];
					if (next <= t) return true;
					float fraction = (float)(time - t) / (next - t);
					pose.position = Vector3.Lerp(p.position, q.position, fraction);
					if (includeRotation) pose.rotation = Quaternion.Slerp(p.rotation, q.rotation, fraction);
				}
				return true;
			}
			return false;
		}

		public bool TryProject(long time, Pose camera, PinholeCamera lens, Vector2Int image,
			out PlaneCrop projected, out PersonSegmenter.Device device, float edgePaddingFraction = 0)
		{
			projected = default;
			device = default;
			if (!TryPoseAt(time, out Pose head, includeRotation: false)) return false;
			device.handheld = avatar.Telemetry.formFactor == DeviceFormFactor.Mobile;
			Quaternion inverse = Quaternion.Inverse(camera.rotation);
			Vector3 eyes = inverse * (head.position - camera.position);
			Vector3 up = inverse * Vector3.up;
			Vector3 foot = eyes - up * Height;
			if (eyes.z <= 0.35f || foot.z <= 0.1f ||
			    !float.IsFinite(eyes.sqrMagnitude) || !float.IsFinite(foot.sqrMagnitude)) return false;

			// A nearby or already processed device is still evidence in another person's crop.
			Vector2 Pixel(Vector3 p) => new(lens.cx + lens.fx * p.x / p.z, lens.cy - lens.fy * p.y / p.z);
			device.pixel = Pixel(eyes);
			device.down = Pixel(foot) - device.pixel;
			device.depth = eyes.z;
			if (eyes.z < 2 || time <= LastExposure) return false;
			Vector3 crown = eyes + up * (0.07f * Height);
			Vector3 feet = crown - up * Height;
			Vector2 top = new(crown.x / crown.z, -crown.y / crown.z);
			Vector2 bottom = new(feet.x / feet.z, -feet.y / feet.z);
			Vector2 middle = (top + bottom) * 0.5f;
			Vector2 axis = bottom - top;
			Vector2 focal = new(lens.fx, lens.fy);
			Vector2 center = Vector2.Scale(middle, focal) + new Vector2(lens.cx, lens.cy);
			Vector2 down = axis * 1.54f;
			Vector2 right = new Vector2(axis.y, -axis.x) * 1.0472f;
			Vector2 dx = Vector2.Scale(right, focal);
			Vector2 dy = Vector2.Scale(down, focal);
			if (dy.sqrMagnitude < 8 * 8 * 1.54f * 1.54f ||
			    !float.IsFinite(dx.sqrMagnitude + dy.sqrMagnitude + center.sqrMagnitude)) return false;
			float w = (Mathf.Abs(dx.x) + Mathf.Abs(dy.x)) * 0.5f + image.x * edgePaddingFraction;
			float h = (Mathf.Abs(dx.y) + Mathf.Abs(dy.y)) * 0.5f + image.y * edgePaddingFraction;
			if (center.x + w < 0 || center.y + h < 0 || center.x - w >= image.x || center.y - h >= image.y)
				return false;

			projected = new PlaneCrop
			{
				time = time, normal = camera.forward,
				centerPixel = center, widthPixels = dx, heightPixels = dy,
				offset = camera.rotation * (new Vector3(middle.x, -middle.y, 1) * eyes.z - eyes),
				right = camera.rotation * new Vector3(right.x, -right.y, 0) * eyes.z,
				down = camera.rotation * new Vector3(down.x, -down.y, 0) * eyes.z
			};
			return true;
		}

		public void Scheduled(long time, long order)
		{
			LastExposure = time;
			LastOrder = order;
		}

		public PersonSegmenter.Observation Publish(PersonSegmenter model, int slot, PlaneCrop next)
		{
			if (next.time < lastJump || next.time <= crop.time) return PersonSegmenter.Observation.Rejected;
			PersonSegmenter.Observation observation = model.CopyResult(slot, texture.GetRawTextureData<byte>(), out Vector2 center);
			// Until the last outline expires, an explicit absence must not expose a larger body collider.
			if (observation == PersonSegmenter.Observation.Absent && hitMode == HitMode.Mask)
				hitMode = HitMode.Suspended;
			if (observation != PersonSegmenter.Observation.Accepted) return observation;

			model.SupportMask(slot).CopyTo(damage);
			// A matching body moves with the projected headset, keeping its crop-relative center close.
			bool confirmed = crop.time != 0 && next.time - crop.time <= LifetimeNs &&
			                 Vector2.Distance(center, centroid) < 0.12f;
			hitMode = confirmed ? HitMode.Mask : HitMode.Collider;
			centroid = center;
			crop = next;
			using (new AndroidTrace("PlayerMasks.UploadMask"))
				texture.Apply(false, false);
			return observation;
		}

		public bool Usable(long now, Vector3 viewer, bool forHits)
		{
			if (crop.time == 0 || now < crop.time || now - crop.time > LifetimeNs) return false;
			if (forHits && hitMode == HitMode.Collider) return false;
			Vector3 head = avatar.HeadTransform.position;

			// Closely aligned devices fall back to ordinary avatar colliders.
			Vector3 ray = head - viewer;
			float distance = ray.magnitude;
			if (distance < 2 || !float.IsFinite(distance)) return false;
			Vector3 direction = ray / distance;
			foreach (PlayerAvatar other in PlayerAvatar.OtherPlayers)
			{
				if (!other || other == avatar || !other.HasSpatialPresence) continue;
				Vector3 delta = other.HeadTransform.position - viewer;
				float depth = Vector3.Dot(delta, direction);
				if (depth <= 0) continue;
				float separation = 0.4f * Height * Mathf.Max(1, depth / distance);
				if ((delta - direction * depth).sqrMagnitude < separation * separation) return false;
			}
			return true;
		}

		public void Draw(bool preview, Camera camera)
		{
			Vector3 center = Center;
			material.SetVector("_Center", center);
			material.SetVector("_Right", crop.right);
			material.SetVector("_Down", crop.down);
			if (!preview) return;
			material.SetColor("_Tint", hitMode switch
			{
				HitMode.Mask => new Color(0, 1, 0.75f, 0.35f),
				HitMode.Suspended => new Color(1, 0.15f, 0.15f, 0.35f),
				_ => new Color(1, 0.65f, 0, 0.35f)
			});
			RenderParams parameters = new(material)
			{
				camera = camera,
				worldBounds = new Bounds(center, Vector3.one * (crop.right + crop.down).magnitude)
			};
			Graphics.RenderPrimitives(parameters, MeshTopology.Triangles, 6);
		}

		private bool CanDamage(int pixel) => (damage[pixel >> 3] & (1 << (pixel & 7))) != 0;

		public bool TryHit(Ray ray, float maxDistance, float radius, out RaycastHit hit)
		{
			hit = default;
			if (hitMode != HitMode.Mask) return false;
			float approach = Vector3.Dot(ray.direction, crop.normal);
			if (approach <= 0.01f) return false;
			float distance = Vector3.Dot(Center - ray.origin, crop.normal) / approach;
			if (distance < 0 || distance > maxDistance) return false;
			Vector3 point = ray.GetPoint(distance);
			Vector3 offset = point - Center;
			float u = Vector3.Dot(offset, crop.right) / crop.right.sqrMagnitude + 0.5f;
			float v = Vector3.Dot(offset, crop.down) / crop.down.sqrMagnitude + 0.5f;
			const int size = PersonSegmenter.Size;
			float x = u * size;
			float y = v * size;
			if (radius <= 0)
			{
				if (x < 0 || y < 0 || x >= size || y >= size) return false;
				if (!CanDamage((int)y * size + (int)x)) return false;
				hit = new RaycastHit { point = point, distance = distance, normal = -crop.normal };
				return true;
			}

			float sx = crop.right.magnitude / size;
			float sy = crop.down.magnitude / size;
			int left = Mathf.Max(0, Mathf.FloorToInt(x - radius / sx));
			int right = Mathf.Min(size - 1, Mathf.FloorToInt(x + radius / sx));
			int top = Mathf.Max(0, Mathf.FloorToInt(y - radius / sy));
			int bottom = Mathf.Min(size - 1, Mathf.FloorToInt(y + radius / sy));
			for (int row = top; row <= bottom; row++)
			for (int column = left; column <= right; column++)
			{
				if (!CanDamage(row * size + column)) continue;
				float dx = Mathf.Max(0, Mathf.Abs(column + 0.5f - x) - 0.5f) * sx;
				float dy = Mathf.Max(0, Mathf.Abs(row + 0.5f - y) - 0.5f) * sy;
				if (dx * dx + dy * dy > radius * radius) continue;
				hit = new RaycastHit { point = point, distance = distance, normal = -crop.normal };
				return true;
			}
			return false;
		}
	}
}
