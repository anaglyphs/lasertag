using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace Anaglyph.Netcode
{
	/// <summary>
	/// Sends the owner's local poses of a few transforms in one message, sampled right before
	/// rendering so it leaves in the frame it was tracked. Everyone else applies it on arrival,
	/// unsmoothed. For tracked objects (head, hands); anything that needs interpolation wants
	/// NetworkTransform. Positions travel in whole millimeters, rotations in 32 bits (≤0.2°).
	/// </summary>
	public class SameFramePoseSync : NetworkBehaviour
	{
		private const float PositionStepsPerMeter = 1000f;
		// an unchanged pose is still resent this often, so a lost last packet cannot leave it stale
		private const int MaxFramesBetweenSends = 15;

		[SerializeField] private Transform[] targets = Array.Empty<Transform>();

		private ushort sentSequence;
		private ushort newestAppliedSequence;
		private bool appliedAny;
		private Poses lastSent;
		private int framesSinceSend;

		public override void OnNetworkSpawn()
		{
			ResetSequence();
			Application.onBeforeRender += SendIfOwner;
		}

		public override void OnNetworkDespawn()
		{
			Application.onBeforeRender -= SendIfOwner;
		}

		protected override void OnOwnershipChanged(ulong previous, ulong current)
		{
			ResetSequence();
		}

		private void ResetSequence()
		{
			sentSequence = 0;
			appliedAny = false;
			lastSent = default;
			framesSinceSend = MaxFramesBetweenSends;
		}

		// after every pose writer
		[BeforeRenderOrder(10000)]
		private void SendIfOwner()
		{
			if (!IsOwner || !isActiveAndEnabled) return;

			using AndroidTrace trace = new("PoseSync.Send");
			var poses = new Poses();
			foreach (Transform target in targets)
				poses.Items.Add(PackedPose.From(target));

			framesSinceSend++;
			if (poses.SamePosesAs(lastSent) && framesSinceSend < MaxFramesBetweenSends) return;

			poses.Sequence = ++sentSequence;
			lastSent = poses;
			framesSinceSend = 0;
			ReceivePosesRpc(poses);
		}

		[Rpc(SendTo.NotOwner, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Owner)]
		private void ReceivePosesRpc(Poses poses)
		{
			// unreliable packets can arrive out of order; the difference stays correct across wraparound
			if (appliedAny && (short)(poses.Sequence - newestAppliedSequence) <= 0) return;

			using AndroidTrace trace = new("PoseSync.Receive");
			appliedAny = true;
			newestAppliedSequence = poses.Sequence;
			int count = Math.Min(poses.Items.Length, targets.Length);
			for (int i = 0; i < count; i++)
				poses.Items[i].ApplyTo(targets[i]);
		}

		private struct PackedPose
		{
			public int X, Y, Z;
			public uint Rotation;

			public static PackedPose From(Transform target)
			{
				target.GetLocalPositionAndRotation(out Vector3 position, out Quaternion rotation);
				Vector3Int steps = Vector3Int.RoundToInt(position * PositionStepsPerMeter);
				return new PackedPose
				{
					X = steps.x,
					Y = steps.y,
					Z = steps.z,
					Rotation = QuaternionCompressor.CompressQuaternion(ref rotation),
				};
			}

			public void ApplyTo(Transform target)
			{
				Quaternion rotation = Quaternion.identity;
				QuaternionCompressor.DecompressQuaternion(ref rotation, Rotation);
				target.SetLocalPositionAndRotation(new Vector3(X, Y, Z) / PositionStepsPerMeter, rotation);
			}

			public bool SameAs(PackedPose other) =>
				X == other.X && Y == other.Y && Z == other.Z && Rotation == other.Rotation;

			// variable length: 2 bytes per axis within ±4 m of the parent, 3 within ±1 km
			public void Write(FastBufferWriter writer)
			{
				BytePacker.WriteValueBitPacked(writer, X);
				BytePacker.WriteValueBitPacked(writer, Y);
				BytePacker.WriteValueBitPacked(writer, Z);
				writer.WriteValueSafe(Rotation);
			}

			public static PackedPose Read(FastBufferReader reader)
			{
				var pose = new PackedPose();
				ByteUnpacker.ReadValueBitPacked(reader, out pose.X);
				ByteUnpacker.ReadValueBitPacked(reader, out pose.Y);
				ByteUnpacker.ReadValueBitPacked(reader, out pose.Z);
				reader.ReadValueSafe(out pose.Rotation);
				return pose;
			}
		}

		private struct Poses : INetworkSerializable
		{
			public ushort Sequence;
			public FixedList128Bytes<PackedPose> Items;

			public bool SamePosesAs(Poses other)
			{
				if (Items.Length != other.Items.Length) return false;
				for (int i = 0; i < Items.Length; i++)
					if (!Items[i].SameAs(other.Items[i])) return false;
				return true;
			}

			public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
			{
				serializer.SerializeValue(ref Sequence);
				if (serializer.IsWriter)
				{
					FastBufferWriter writer = serializer.GetFastBufferWriter();
					writer.WriteByteSafe((byte)Items.Length);
					foreach (PackedPose pose in Items)
						pose.Write(writer);
				}
				else
				{
					FastBufferReader reader = serializer.GetFastBufferReader();
					reader.ReadByteSafe(out byte count);
					Items.Clear();
					for (int i = 0; i < count && i < Items.Capacity; i++)
						Items.Add(PackedPose.Read(reader));
				}
			}
		}
	}
}
