using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace Anaglyph.LaserTag.Player
{
	/// <summary>Length-prefixed records with a bounded background disk queue and recoverable partial files.</summary>
	internal sealed class MaskRecordingFile : IDisposable
	{
		private const int BlockSize = 320 * 1024;
		private readonly BlockingCollection<byte[]> available = new();
		private readonly BlockingCollection<ArraySegment<byte>> queued = new();
		private readonly MemoryStream block = new(BlockSize);
		private readonly BinaryWriter writer;
		private readonly FileStream file;
		private readonly Thread worker;
		private readonly string path;
		private volatile string failure;
		private int start;
		private long sent;
		private long lastFlush;

		public long Bytes => sent + block.Position;
		public string Failure => failure;
		public string Name => Path.GetFileName(path);

		public void Fail(string reason) => failure ??= reason;

		public MaskRecordingFile(string path)
		{
			this.path = path;
			writer = new BinaryWriter(block);
			for (int i = 0; i < 8; i++) available.Add(new byte[BlockSize]);
			worker = new Thread(WriteBlocks) { IsBackground = true, Name = "Player mask recording" };
			file = new FileStream(path + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
			worker.Start();
		}

		public BinaryWriter Begin(byte kind, long time)
		{
			start = (int)block.Position;
			writer.Write(0);
			writer.Write(kind);
			writer.Write(time);
			return writer;
		}

		public void End(ReadOnlySpan<byte> vertices = default, ReadOnlySpan<byte> indices = default)
		{
			int size = (int)block.Position - start - sizeof(int) + vertices.Length + indices.Length;
			BinaryPrimitives.WriteInt32LittleEndian(block.GetBuffer().AsSpan(start), size);
			// A single chunk can span several disk blocks. Only complete records survive recovery.
			Append(vertices);
			Append(indices);
			if (block.Position >= BlockSize / 2) Flush();
		}

		private void Append(ReadOnlySpan<byte> bytes)
		{
			while (!bytes.IsEmpty && failure == null)
			{
				int count = Math.Min(bytes.Length, BlockSize - (int)block.Position);
				block.Write(bytes[..count]);
				bytes = bytes[count..];
				if (block.Position == BlockSize) Flush();
			}
		}

		public void FlushIfDue(long now)
		{
			if (now - lastFlush < 500_000_000) return;
			lastFlush = now;
			Flush();
		}

		private void Flush()
		{
			int length = (int)block.Position;
			if (length == 0) return;
			if (failure == null)
			{
				if (length > BlockSize || !available.TryTake(out byte[] buffer, 250))
					failure = "Storage could not keep up";
				else
				{
					Buffer.BlockCopy(block.GetBuffer(), 0, buffer, 0, length);
					queued.Add(new ArraySegment<byte>(buffer, 0, length));
					sent += length;
				}
			}
			block.SetLength(0);
		}

		private void WriteBlocks()
		{
			try
			{
				using (file)
				{
					foreach (ArraySegment<byte> part in queued.GetConsumingEnumerable())
					{
						file.Write(part.Array, 0, part.Count);
						available.Add(part.Array);
					}
				}
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				failure = e.Message;
			}
		}

		public void Dispose()
		{
			Flush();
			queued.CompleteAdding();
			writer.Dispose();
			if (!worker.Join(1500))
			{
				failure = "Still draining the disk queue";
				return;
			}
			queued.Dispose();
			available.Dispose();
			if (failure != null) return;
			try
			{
				File.Move(path + ".partial", path);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				failure = e.Message;
			}
		}
	}
}
