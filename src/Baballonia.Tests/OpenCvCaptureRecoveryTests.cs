using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.OpenCVCapture;
using Baballonia.SDK;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests;

[TestClass]
public sealed class OpenCvCaptureRecoveryTests
{
    private sealed class FakeVideoCapture(Func<Mat, bool> onRead, bool opened = true) : IOpenCvVideoCapture
    {
        public int ReadCalls;
        public int DisposeCalls;
        public bool IsOpened => opened;
        public void Configure() { }

        public bool Read(Mat frame)
        {
            Interlocked.Increment(ref ReadCalls);
            return onRead(frame);
        }

        public void Dispose() => Interlocked.Increment(ref DisposeCalls);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                Assert.Fail("Condition was not met within timeout.");
            await Task.Delay(15);
        }
    }

    [TestMethod]
    public async Task ConsecutiveReadFailures_DisposeAndReopenCaptureAutomatically()
    {
        var instances = new List<FakeVideoCapture>();
        int openCount = 0;

        IOpenCvVideoCapture Factory(string src, bool local, int idx)
        {
            var generation = Interlocked.Increment(ref openCount);
            FakeVideoCapture fake;
            if (generation == 1)
            {
                int delivered = 0;
                fake = new FakeVideoCapture(frame =>
                {
                    if (Interlocked.Increment(ref delivered) <= 2)
                    {
                        frame.Create(8, 8, MatType.CV_8UC1);
                        frame.SetTo(Scalar.All(100));
                        return true;
                    }
                    // Simulate USB camera freezing / failing reads.
                    return false;
                });
            }
            else
            {
                fake = new FakeVideoCapture(frame =>
                {
                    frame.Create(8, 8, MatType.CV_8UC1);
                    frame.SetTo(Scalar.All(200));
                    Thread.Sleep(5);
                    return true;
                });
            }
            lock (instances) instances.Add(fake);
            return fake;
        }

        var options = new OpenCvCaptureOptions
        {
            ConsecutiveFailureReopenThreshold = 3,
            StallTimeout = TimeSpan.FromSeconds(5),
            ReadHangTimeout = TimeSpan.FromSeconds(5),
            InitialReadBackoffMs = 5,
            MaxReadBackoffMs = 10,
            InitialReconnectDelay = TimeSpan.FromMilliseconds(20),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(50)
        };

        using var capture = new OpenCvCapture("0", NullLogger<OpenCvCapture>.Instance, options, Factory);
        Assert.IsTrue(await capture.StartCapture());

        await WaitUntilAsync(() => openCount >= 2 && capture.IsReady && capture.FramesReceived >= 4,
            TimeSpan.FromSeconds(5));

        var diagnostics = capture.GetDiagnostics();
        Assert.AreEqual(CaptureConnectionState.Streaming, diagnostics.State);
        Assert.IsTrue(diagnostics.ReconnectAttempts >= 1);
        Assert.AreEqual(1, instances[0].DisposeCalls, "First wedged capture must be disposed before reopening.");

        Assert.IsTrue(await capture.StopCapture());
    }

    [TestMethod]
    public async Task HungRead_WatchdogRetiresStuckSessionAndReopensCapture()
    {
        using var releaseHungRead = new ManualResetEventSlim(false);
        var instances = new List<FakeVideoCapture>();
        int openCount = 0;

        IOpenCvVideoCapture Factory(string src, bool local, int idx)
        {
            var generation = Interlocked.Increment(ref openCount);
            FakeVideoCapture fake;
            if (generation == 1)
            {
                int count = 0;
                fake = new FakeVideoCapture(frame =>
                {
                    if (Interlocked.Increment(ref count) == 1)
                    {
                        frame.Create(8, 8, MatType.CV_8UC1);
                        frame.SetTo(Scalar.All(50));
                        return true;
                    }
                    // Block indefinitely inside native Read() until test releases it.
                    releaseHungRead.Wait(TimeSpan.FromSeconds(10));
                    return false;
                });
            }
            else
            {
                fake = new FakeVideoCapture(frame =>
                {
                    frame.Create(8, 8, MatType.CV_8UC1);
                    frame.SetTo(Scalar.All(180));
                    Thread.Sleep(5);
                    return true;
                });
            }
            lock (instances) instances.Add(fake);
            return fake;
        }

        var options = new OpenCvCaptureOptions
        {
            ReadHangTimeout = TimeSpan.FromMilliseconds(120),
            StallTimeout = TimeSpan.FromSeconds(5),
            InitialReconnectDelay = TimeSpan.FromMilliseconds(20),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(50)
        };

        using var capture = new OpenCvCapture("0", NullLogger<OpenCvCapture>.Instance, options, Factory);
        try
        {
            Assert.IsTrue(await capture.StartCapture());

            await WaitUntilAsync(() => openCount >= 2 && capture.IsReady && capture.FramesReceived >= 3,
                TimeSpan.FromSeconds(5));

            // Stuck first capture must NOT be disposed from another thread while still blocked in Read().
            Assert.AreEqual(0, instances[0].DisposeCalls);
            var diagnostics = capture.GetDiagnostics();
            Assert.IsTrue(diagnostics.ReconnectAttempts >= 1);
            Assert.AreEqual(CaptureConnectionState.Streaming, diagnostics.State);
        }
        finally
        {
            releaseHungRead.Set();
            await capture.StopCapture();
        }

        await WaitUntilAsync(() => instances[0].DisposeCalls == 1, TimeSpan.FromSeconds(3));
    }
}
