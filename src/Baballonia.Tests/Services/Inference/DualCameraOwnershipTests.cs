using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using System.Threading.Tasks;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public sealed class DualCameraOwnershipTests
{
    private sealed class Camera : IVideoSource
    {
        public Mat? Next;
        public Mat? GetFrame(ColorType? color = null)
        {
            var frame = Next;
            Next = null;
            return frame;
        }

        public bool Start() => true;
        public bool Stop() => true;
        public void Dispose() => Next?.Dispose();
    }

    [TestMethod]
    public async Task StalledPeerCanStillPreviewButCannotSupplyCalibrationSamples()
    {
        static Mat Frame() => new(4, 4, MatType.CV_8UC1, Scalar.All(40));
        var left = new Camera { Next = Frame() };
        var right = new Camera();
        using var dual = new DualCameraSource { LeftCam = left, RightCam = right };
        using var initial = dual.GetFrame();
        Assert.IsTrue(dual.HasStaleEye);
        left.Next = Frame();
        right.Next = Frame();
        using var pair = dual.GetFrame();
        Assert.IsFalse(dual.HasStaleEye);
        await Task.Delay(250);
        left.Next = Frame();
        using var stale = dual.GetFrame();
        Assert.IsNotNull(stale);
        Assert.IsTrue(dual.HasStaleEye);
        right.Next = Frame();
        left.Next = Frame();
        using var recovered = dual.GetFrame();
        Assert.IsFalse(dual.HasStaleEye);
    }

    [TestMethod]
    public void TwoCameras_RetainEachFrameUntilReplacementOrShutdown()
    {
        var left = new Camera();
        var right = new Camera();
        using var dual = new DualCameraSource { LeftCam = left, RightCam = right };
        var first = left.Next = new Mat(4, 6, MatType.CV_8UC1, Scalar.All(7));
        using var initial = dual.GetFrame();
        Assert.IsNotNull(initial);
        Assert.IsFalse(first.IsDisposed);

        var peer = right.Next = new Mat(2, 3, MatType.CV_8UC1, Scalar.All(8));
        using var paired = dual.GetFrame();
        Assert.IsNotNull(paired);
        Assert.AreEqual(new Size(6, 2), paired.Size());
        Assert.AreEqual((byte)7, paired.At<byte>(0, 0));
        Assert.AreEqual((byte)8, paired.At<byte>(0, 3));

        var replacement = left.Next = new Mat(2, 3, MatType.CV_8UC1, Scalar.All(9));
        using var latest = dual.GetFrame();
        Assert.IsNotNull(latest);
        Assert.IsTrue(first.IsDisposed);
        Assert.IsFalse(peer.IsDisposed);
        dual.Dispose();
        Assert.IsTrue(peer.IsDisposed);
        Assert.IsTrue(replacement.IsDisposed);
        Assert.AreEqual((byte)7, initial.At<byte>(0, 6));
        Assert.AreEqual((byte)9, latest.At<byte>(0, 0));
        Assert.AreEqual((byte)8, latest.At<byte>(0, 3));
    }

    [TestMethod]
    public void OneCamera_RepeatsStridedRowsAndReleasesInputImmediately()
    {
        using var padded = new Mat(2, 4, MatType.CV_8UC1, Scalar.All(0));
        padded.Set(0, 1, (byte)11);
        padded.Set(1, 2, (byte)22);
        var frame = new Mat(padded, new Rect(1, 0, 2, 2));
        using var dual = new DualCameraSource { RightCam = new Camera { Next = frame } };
        using var pair = dual.GetFrame();
        Assert.IsNotNull(pair);
        Assert.IsFalse(dual.HasStaleEye);
        Assert.IsTrue(frame.IsDisposed);
        Assert.AreEqual(new Size(4, 2), pair.Size());
        Assert.AreEqual((byte)11, pair.At<byte>(0, 0));
        Assert.AreEqual((byte)11, pair.At<byte>(0, 2));
        Assert.AreEqual((byte)22, pair.At<byte>(1, 1));
        Assert.AreEqual((byte)22, pair.At<byte>(1, 3));
        Assert.IsNull(dual.GetFrame());
    }
}
