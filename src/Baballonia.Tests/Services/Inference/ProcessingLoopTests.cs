using System;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class ProcessingLoopTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed class FrameSignal : IVideoSource
    {
        private readonly ManualResetEvent _ready = new(false);
        private readonly WaitHandle[] _handles;
        public int Reads;

        public FrameSignal() => _handles = [_ready];
        public WaitHandle[] GetFrameWaitHandles() => _handles;
        public bool Start() => true;
        public bool Stop() => true;
        public void Publish() => _ready.Set();
        public Mat? GetFrame(ColorType? color = null)
        {
            _ready.Reset();
            Interlocked.Increment(ref Reads);
            return null;
        }

        public void Dispose() => _ready.Dispose();
    }

    private sealed class TestFace() : FaceProcessingPipeline(new FacePipelineEventBus())
    {
        public Action? OnFrame;
        public override float[] RunUpdate()
        {
            VideoSource!.GetFrame();
            OnFrame?.Invoke();
            return [1f];
        }
    }

    private sealed class TestEye() : EyeProcessingPipeline(new EyePipelineEventBus())
    {
        public override float[] RunUpdate()
        {
            VideoSource!.GetFrame();
            return [2f];
        }
    }

    private static ProcessingLoopService Start(TestFace face, TestEye eye) =>
        new(NullLogger<ProcessingLoopService>.Instance, eye, face,
            new FacePipelineEventBus(), new EyePipelineEventBus(), null!, null!);

    [TestMethod]
    public void BlockedFaceInferenceDoesNotDelayEye()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var gotEye = new ManualResetEventSlim();
        using var gotFace = new ManualResetEventSlim();
        var faceSource = new FrameSignal();
        var eyeSource = new FrameSignal();
        using var face = new TestFace { VideoSource = faceSource };
        using var eye = new TestEye { VideoSource = eyeSource };
        face.OnFrame = () =>
        {
            entered.Set();
            release.Wait(Timeout);
        };
        using var loop = Start(face, eye);
        loop.ExpressionChangeEvent += e =>
        {
            if (e.EyeExpression is [2f] && e.FaceExpression == null) gotEye.Set();
            if (e.FaceExpression is [1f] && e.EyeExpression == null) gotFace.Set();
        };
        try
        {
            faceSource.Publish();
            Assert.IsTrue(entered.Wait(Timeout));
            eyeSource.Publish();
            Assert.IsTrue(gotEye.Wait(Timeout));
            Assert.IsFalse(gotFace.IsSet);
        }
        finally
        {
            release.Set();
        }
        Assert.IsTrue(gotFace.Wait(Timeout));
        Assert.AreEqual(1, Volatile.Read(ref eyeSource.Reads));
    }

    [TestMethod]
    public async Task PauseResumeSourceChangesAndIdleDisposalWakeWorkers()
    {
        using var received = new AutoResetEvent(false);
        using var face = new TestFace();
        using var eye = new TestEye();
        using var loop = Start(face, eye);
        loop.ExpressionChangeEvent += _ => received.Set();
        loop.Pause();
        var first = new FrameSignal();
        face.VideoSource = first;
        first.Publish();
        Assert.IsFalse(received.WaitOne(60));
        Assert.AreEqual(0, Volatile.Read(ref first.Reads));

        loop.Start();
        Assert.IsTrue(received.WaitOne(Timeout));
        Assert.IsFalse(received.WaitOne(60));
        Assert.AreEqual(1, Volatile.Read(ref first.Reads));

        var second = new FrameSignal();
        face.VideoSource = second;
        first.Dispose();
        second.Publish();
        Assert.IsTrue(received.WaitOne(Timeout));
        Assert.AreEqual(1, Volatile.Read(ref second.Reads));

        loop.Pause();
        await Task.Run(loop.Dispose).WaitAsync(Timeout);
        second.Publish();
        Assert.IsFalse(received.WaitOne(60));
    }

    [TestMethod]
    public void ThreeTransientErrorsAndAFailingSubscriberDoNotDisconnectCamera()
    {
        var source = new FrameSignal();
        using var face = new TestFace { VideoSource = source };
        using var eye = new TestEye();
        using var attempted = new AutoResetEvent(false);
        using var delivered = new AutoResetEvent(false);
        face.OnFrame = () =>
        {
            attempted.Set();
            if (source.Reads % 4 != 0) throw new InvalidOperationException("Simulated frame error");
        };
        using var loop = Start(face, eye);
        loop.ExpressionChangeEvent += _ => throw new InvalidOperationException("Simulated subscriber failure");
        loop.ExpressionChangeEvent += _ => delivered.Set();
        for (int i = 1; i <= 8; i++)
        {
            source.Publish();
            Assert.IsTrue(attempted.WaitOne(Timeout));
            if (i % 4 == 0) Assert.IsTrue(delivered.WaitOne(Timeout));
        }
        Assert.AreEqual(8, Volatile.Read(ref source.Reads));
    }
}
