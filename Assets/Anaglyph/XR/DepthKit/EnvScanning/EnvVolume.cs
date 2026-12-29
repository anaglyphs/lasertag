using System;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Anaglyph.XR.DepthKit.EnvScanning
{
	/// <summary>
	/// The chunked TSDF volume on the GPU: the chunk table (dense over the playspace),
	/// the chunk data atlas (a 3D texture of reserved chunks), the reservation counter
	/// and the per-chunk change sums. <see cref="EnvScanner"/> owns the kernels
	/// </summary>
	public sealed class EnvVolume : IDisposable
	{
		private readonly EnvScanner scanner;

		internal ComputeBuffer ChunkStates { get; private set; }
		internal int Generation { get; private set; }
		public ComputeBuffer ChunkTable { get; private set; }
		public RenderTexture ChunkData { get; private set; }

		/// <summary>Chunks per axis in the data atlas: powers of two, rounded up from what was asked for.</summary>
		public int3 DataDims { get; }
		public int MaxNumChunks { get; }

		public bool IsCreated => ChunkData != null;

		internal EnvVolume(EnvScanner scanner, int3 dataDims, int voxPerChunkDim, int chunkTableLength, string name)
		{
			this.scanner = scanner;
			DataDims = dataDims = math.ceilpow2(math.max(dataDims, 1));
			MaxNumChunks = dataDims.x * dataDims.y * dataDims.z;

			ChunkStates = new ComputeBuffer(1 + 2 * MaxNumChunks, sizeof(uint));
			ChunkTable = new ComputeBuffer(chunkTableLength, sizeof(int));

			// R -> TSDF value, G -> integration count (as an unsigned byte)
			ChunkData = new RenderTexture(new RenderTextureDescriptor
			{
				width = dataDims.x * voxPerChunkDim,
				height = dataDims.y * voxPerChunkDim,
				volumeDepth = dataDims.z * voxPerChunkDim,
				msaaSamples = 1,
				useMipMap = false,
				graphicsFormat = GraphicsFormat.R8G8_SNorm,
				dimension = TextureDimension.Tex3D,
				enableRandomWrite = true
			}) { name = name };
		}

		/// <summary>Empties the table, counters and every voxel.</summary>
		public void Clear()
		{
			if (!IsCreated) return;
			Generation++;
			scanner.ClearVolume(this);
		}

		public void Dispose()
		{
			ChunkStates?.Release();
			ChunkTable?.Release();
			if (ChunkData) UnityEngine.Object.Destroy(ChunkData);
			ChunkStates = null;
			ChunkTable = null;
			ChunkData = null;
		}
	}
}
