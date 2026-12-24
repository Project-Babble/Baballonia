using System.Threading;
using System.Threading.Tasks;
using Baballonia.SDK;
using Baballonia.Services;
using Baballonia.Services.events;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public sealed class CaptureSignalTests
{
    private sealed class FakeCapture() : Capture("test", NullLogger.Instance)
    {
        public void Publish(Mat frame, bool ready = true)
        {
            IsReady = ready;
            SetRawMat(frame);
        }

        public void Clear() => ClearRawMat();
        public override Task<bool> StartCapture() => Task.FromResult(true);
        public override Task<bool> StopCapture() => Task.FromResult(true);
    }

    private static Mat Frame(byte value) => new(3, 4, MatType.CV_8UC1, Scalar.All(value));
    private static SingleCameraSource Source(Capture capture) => new(NullLogger.Instance, capture, "test");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FaceCropMatchesFullGrayConversionWithAndWithoutRawPreview(bool redChannel)
    {
        var capture = new FakeCapture();
        var bus = new FacePipelineEventBus();
        using var pipeline = new FaceProcessingPipeline(bus)
        {
            VideoSource = Source(capture),
            ImageTransformer = new ImageTransformer
            {
                Transformation = new CameraSettings(Camera.Face, new RegionOfInterest(43, 34, 325, 289),
                    Gamma: 1.2f, UseRedChannel: redChannel)
            }
        };
        using var color = new Mat(480, 640, MatType.CV_8UC3);
        Cv2.Randu(color, Scalar.All(0), Scalar.All(256));
        using var gray = color.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var first = new Mat();
        using var second = new Mat();
        int outputs = 0, raw = 0;
        bus.Subscribe<FacePipelineEvents.NewTransformedFrameEvent>(e => e.image.CopyTo(outputs++ == 0 ? first : second));
        capture.Publish(color.Clone());
        pipeline.RunUpdate();
        bus.Subscribe<FacePipelineEvents.NewFrameEvent>(e =>
        {
            raw++;
            Assert.AreEqual(0d, Cv2.Norm(gray, e.image));
        });
        capture.Publish(color.Clone());
        pipeline.RunUpdate();
        Assert.AreEqual(1, raw);
        Assert.AreEqual(2, outputs);
        Assert.AreEqual(0d, Cv2.Norm(first, second));
    }

    [TestMethod]
    public void Publish_ReplacesPendingFrameAndResetsSignalOnAcquisition()
    {
        using var capture = new FakeCapture();
        var ready = capture.FrameWaitHandle;
        Assert.IsFalse(ready.WaitOne(0));
        var old = Frame(1);
        capture.Publish(old);
        Assert.IsTrue(ready.WaitOne(0));
        var latest = Frame(2);
        capture.Publish(latest);
        Assert.IsTrue(old.IsDisposed);
        Assert.IsTrue(ready.WaitOne(0));
        using var acquired = capture.AcquireRawMat();
        Assert.AreSame(latest, acquired);
        Assert.IsFalse(ready.WaitOne(0));
        Assert.IsNull(capture.AcquireRawMat());
        Assert.AreEqual(2L, capture.FramesReceived);
    }

    [TestMethod]
    public void DisconnectAndDispose_ClearPendingAndLateFrames()
    {
        var capture = new FakeCapture();
        using var source = Source(capture);
        var ready = capture.FrameWaitHandle;
        var stale = Frame(1);
        capture.Publish(stale, ready: false);
        Assert.IsNull(source.GetFrame());
        Assert.IsTrue(stale.IsDisposed);
        Assert.IsFalse(ready.WaitOne(0));
        var cleared = Frame(2);
        capture.Publish(cleared);
        capture.Clear();
        Assert.IsTrue(cleared.IsDisposed);
        Assert.IsFalse(ready.WaitOne(0));
        var buffered = Frame(3);
        capture.Publish(buffered);
        source.Dispose();
        Assert.IsTrue(buffered.IsDisposed);
        Assert.AreEqual(0, source.GetFrameWaitHandles().Length);
        var late = Frame(4);
        capture.Publish(late);
        Assert.IsTrue(late.IsDisposed);
        Assert.IsNull(capture.AcquireRawMat());
    }

    [TestMethod]
    public void ConversionAndEmptyInput_ReleaseRawImages()
    {
        var capture = new FakeCapture();
        using var source = Source(capture);
        var empty = new Mat();
        capture.Publish(empty);
        Assert.IsNull(source.GetFrame(ColorType.Gray8));
        Assert.IsTrue(empty.IsDisposed);

        var color = new Mat(3, 4, MatType.CV_8UC3, Scalar.All(20));
        capture.Publish(color);
        using var converted = source.GetFrame(ColorType.Gray8);
        Assert.IsTrue(color.IsDisposed);
        Assert.IsNotNull(converted);
        Assert.AreEqual((byte)20, converted.At<byte>(0, 0));
    }

    [TestMethod]
    public void DualCamera_UsesLatestPeerAndInvalidatesDetachedFeed()
    {
        var left = new FakeCapture();
        var right = new FakeCapture();
        using var leftSource = Source(left);
        using var dual = new DualCameraSource { LeftCam = leftSource, RightCam = Source(right) };
        var handles = dual.GetFrameWaitHandles();
        Assert.AreSame(handles, dual.GetFrameWaitHandles());
        Assert.AreEqual(2, handles.Length);
        left.Publish(Frame(1));
        right.Publish(Frame(2));
        using var first = dual.GetFrame();
        Assert.IsNotNull(first);
        Assert.AreEqual(WaitHandle.WaitTimeout, WaitHandle.WaitAny(handles, 0));
        right.Publish(Frame(3));
        Assert.AreEqual(1, WaitHandle.WaitAny(handles, 0));
        using var second = dual.GetFrame();
        Assert.IsNotNull(second);
        Assert.AreEqual((byte)1, second.At<byte>(0, 0));
        Assert.AreEqual((byte)3, second.At<byte>(0, 4));
        Assert.IsNull(dual.GetFrame());
        dual.LeftCam = null;
        Assert.AreEqual(1, dual.GetFrameWaitHandles().Length);
        right.Publish(Frame(4));
        using var single = dual.GetFrame();
        Assert.IsNotNull(single);
        Assert.AreEqual((byte)4, single.At<byte>(0, 0));
        Assert.AreEqual((byte)4, single.At<byte>(0, 4));
    }
}
