using Anaglyph.XR.SharedSpaces;
using NUnit.Framework;

namespace Anaglyph.LaserTag.Tests
{
	public class FrameStandInTests
	{
		[Test]
		public void TheLowestHeadsetIsNamedWhenNoneIs()
		{
			Assert.AreEqual(3ul, FrameStandIn.Choose(null, new ulong[] { 7, 3, 5 }));
		}

		[Test]
		public void TheOneNamedStaysWhileItIsStillThere()
		{
			Assert.AreEqual(7ul, FrameStandIn.Choose(7, new ulong[] { 3, 7, 5 }));
		}

		[Test]
		public void AnotherIsNamedOnceTheOneNamedIsGone()
		{
			Assert.AreEqual(5ul, FrameStandIn.Choose(3, new ulong[] { 7, 5 }));
		}

		[Test]
		public void NoOneIsNamedWithNoHeadsets()
		{
			Assert.IsNull(FrameStandIn.Choose(3, new ulong[0]));
		}
	}
}
