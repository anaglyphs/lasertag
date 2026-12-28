using UnityEngine;

namespace Anaglyph.Audio
{
	public struct SoundRoute
	{
		public Vector3 apparentSource;
		public float gain;
		/// <summary>0 clear, 1 fully muffled.</summary>
		public float muffle;
	}

	/// <summary>How a sound reaches the listener around what stands between them.</summary>
	public interface ISoundRouting
	{
		/// <summary>False leaves the original position, volume and tone intact.</summary>
		bool TryRoute(Vector3 source, out SoundRoute route);
	}
}
