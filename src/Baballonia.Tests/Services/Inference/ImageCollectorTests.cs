using Baballonia.Services.Inference;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class ImageCollectorTests
{
    [TestMethod]
    public void ReusedAdaptersFollowResizedAndReplacedMats()
    {
        using var left = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(12));
        using var right = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(34));
        using var replacement = new Mat(6, 9, MatType.CV_8UC1, Scalar.All(78));
        using var collector = new ImageCollector();
        for (var i = 0; i < 5; i++)
            collector.CollectPlanes(left, right);

        left.Create(6, 9, MatType.CV_8UC1);
        right.Create(6, 9, MatType.CV_8UC1);
        left.SetTo(Scalar.All(23));
        right.SetTo(Scalar.All(56));
        for (var i = 0; i < 4; i++)
            Assert.IsNull(collector.CollectPlanes(left, right));

        var planes = collector.CollectPlanes(left, replacement);
        Assert.IsNotNull(planes);
        for (var i = 0; i < planes.Length; i++)
        {
            Assert.AreEqual(new Size(9, 6), planes[i].Size());
            var expected = i == 0 ? 78 : i % 2 == 0 ? 56 : 23;
            Assert.AreEqual((byte)expected, planes[i].At<byte>(5, 8));
        }
    }

    [TestMethod]
    public void PackedFramesKeepNewestRightLeftOrderAcrossRotations()
    {
        using var collector = new ImageCollector();
        using var packed = new Mat(8, 8, MatType.CV_8UC2);
        for (var frame = 1; frame <= 10; frame++)
        {
            packed.SetTo(new Scalar(frame, frame + 100));
            var planes = collector.CollectPlanes(packed);
            if (frame <= 4)
            {
                Assert.IsNull(planes);
                continue;
            }

            Assert.IsNotNull(planes);
            for (var channel = 0; channel < planes.Length; channel++)
            {
                var expected = frame - channel / 2 + (channel % 2 == 0 ? 100 : 0);
                Assert.AreEqual((byte)expected, planes[channel].At<byte>(0, 0));
            }
        }
    }
}
