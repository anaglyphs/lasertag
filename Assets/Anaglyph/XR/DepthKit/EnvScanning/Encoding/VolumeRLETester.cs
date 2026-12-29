using System.Text;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Utilities.XR;

namespace Anaglyph.XR.DepthKit.EnvScanning.Encoding
{
	/// <summary>Checks the chunk codec against the live scan at this position.</summary>
	public class VolumeRLETester : MonoBehaviour
	{
		private bool running;
		private int uncompressedSize;
		private int compressedSize;
		private int mismatches;

		private readonly StringBuilder reportText = new();

		private void Start() => TestLoop().RunUntilCancelled();

		private void OnEnable()
		{
			if (didStart && !running) TestLoop().RunUntilCancelled();
		}

		private async Awaitable TestLoop()
		{
			EnvScanner scanner = EnvScanner.Instance;
			using EnvScanner.ChunkReadbackBuffer readbackBuffer = scanner.CreateChunkReadbackBuffer();
			using NativeArray<EnvScanner.Voxel> decodedVoxels = new(readbackBuffer.data.Length, Allocator.Persistent);
			using NativeList<byte> compressedData = new(Allocator.Persistent);
			running = true;
			try
			{
				while (this && scanner && isActiveAndEnabled)
				{
					int3 chunkCoord = scanner.WorldPosToChunkCoord(transform.position);
					int chunkIndex = scanner.ChunkCoordToChunkIndex(chunkCoord);

					bool success = await scanner.ReadbackChunkInto(chunkIndex, readbackBuffer);
					if (!this || !isActiveAndEnabled) return;
					if (!success)
					{
						await Awaitable.NextFrameAsync(destroyCancellationToken);
						continue;
					}
					NativeArray<EnvScanner.Voxel> voxels = readbackBuffer.data;

					await VolumeRLE.EncodeChunk(voxels, compressedData);

					success = await VolumeRLE.DecodeChunk(compressedData.AsArray(), decodedVoxels);

					if (!success) Debug.LogError("Chunk decode failed!");

					int mismatchCount = 0;

					for (int i = 0; i < decodedVoxels.Length; i++)
						if (voxels[i].value != decodedVoxels[i].value)
							mismatchCount++;

					uncompressedSize = voxels.Length * EnvScanner.Voxel.stride;
					compressedSize = compressedData.Length;
					mismatches = mismatchCount;
					float ratio = compressedSize / (float)uncompressedSize;

					reportText.Clear();
					reportText.AppendLine($"Ratio -------- {ratio}");
					reportText.AppendLine($"Compressed --- {compressedSize}");
					reportText.AppendLine($"Uncompressed - {uncompressedSize}");
					reportText.AppendLine($"Mismatches --- {mismatchCount}");

					Debug.Log(reportText.ToString());
				}
			}
			finally
			{
				running = false;
			}
		}

		private void Update()
		{
			EnvScanner scanner = EnvScanner.Instance;

			if (!scanner) return;

			int3 chunkCoord = scanner.WorldPosToChunkCoord(transform.position);

			scanner.DrawChunkBounds(chunkCoord, Color.red);
			XRGizmos.DrawSphere(transform.position, 0.1f, Color.red);

			XRGizmos.DrawString(reportText.ToString(), transform.position, transform.rotation, Color.red);
		}
	}
}
