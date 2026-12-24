using System;
using System.Collections.Generic;
using System.Threading;
using Baballonia.Services;
using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;
using Baballonia.ViewModels.SplitViewPane;
using Baballonia.Views;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.ViewModels;

[TestClass]
public class CameraPreviewTests
{
    [TestMethod]
    public void Viewport_AllowsFirstFrameAndPartialVisibilityButSkipsScrolledAwayImages()
    {
        var size = new Avalonia.Size(192, 192);
        var below = new Avalonia.Rect(0, 250, 300, 600);
        Assert.IsTrue(HomePageView.InViewport(default, below));
        Assert.IsTrue(HomePageView.InViewport(size, null));
        Assert.IsFalse(HomePageView.InViewport(size, below));
        Assert.IsFalse(HomePageView.InViewport(size, new Avalonia.Rect(0, -700, 300, 600)));
        Assert.IsTrue(HomePageView.InViewport(size, new Avalonia.Rect(0, 191, 300, 600)));
    }

    [TestMethod]
    public void FacePreview_ReusesOwnedCopyAndCoalescesToLatestFrame()
    {
        var bus = new FacePipelineEventBus();
        var posts = new Queue<Action>();
        Mat? first = null;
        var values = new List<byte>();
        using var preview = new CameraPreview(bus, Camera.Face, false, image =>
        {
            if (first == null) first = image;
            else if (values.Count == 1) Assert.AreSame(first, image);
            values.Add(image.At<byte>(0, 0));
        }, posts.Enqueue);

        void Publish(byte value)
        {
            using var source = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(value));
            bus.Publish(new FacePipelineEvents.NewTransformedFrameEvent(source));
        }

        Publish(11);
        posts.Dequeue()();
        Thread.Sleep(50); // The preview samples at most 30 frames per second.
        Publish(22);
        posts.Dequeue()();
        Thread.Sleep(50);
        Publish(33);
        Thread.Sleep(50);
        Publish(44);
        Assert.AreEqual(1, posts.Count);
        posts.Dequeue()();
        CollectionAssert.AreEqual(new byte[] { 11, 22, 44 }, values);
        preview.Dispose();
        Assert.IsTrue(first!.IsDisposed);
    }

    [TestMethod]
    public void SwitchingModes_DiscardsOldCallbacksAndSelectsOnlyTheRequestedEye()
    {
        var bus = new EyePipelineEventBus();
        var posts = new Queue<Action>();
        var values = new List<byte>();
        void Show(Mat mat) => values.Add(mat.At<byte>(0, 0));
        using var halves = new Mat(2, 4, MatType.CV_8UC1, Scalar.All(10));
        using var right = new Mat(halves, new Rect(2, 0, 2, 2));
        right.SetTo(Scalar.All(20));
        using var channels = new Mat(2, 2, MatType.CV_8UC2, new Scalar(30, 40));
        using (var old = new CameraPreview(bus, Camera.Left, true, Show, posts.Enqueue))
        {
            bus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(channels));
            Assert.AreEqual(0, posts.Count);
            bus.Publish(new EyePipelineEvents.NewFrameEvent(halves));
        }
        using var left = new CameraPreview(bus, Camera.Left, false, Show, posts.Enqueue);
        using var crop = new CameraPreview(bus, Camera.Right, true, Show, posts.Enqueue);
        bus.Publish(new EyePipelineEvents.NewFrameEvent(halves));
        bus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(channels));
        while (posts.TryDequeue(out var post)) post();
        CollectionAssert.AreEqual(new byte[] { 20, 30 }, values);
    }
}
