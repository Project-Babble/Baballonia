using Baballonia.IPCameraCapture;
using Baballonia.SDK;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.Tests;

[TestClass]
public class IpCameraCaptureRecoveryTests
{
    private static readonly byte[] BlueJpeg = CreateSolidJpeg(32, 24, new Scalar(220, 20, 20));
    private static readonly byte[] GreenJpeg = CreateSolidJpeg(32, 24, new Scalar(20, 220, 20));
    private static readonly byte[] RedJpeg = CreateSolidJpeg(32, 24, new Scalar(20, 20, 220));

    private static byte[] CreateSolidJpeg(int width, int height, Scalar bgr)
    {
        using var mat = new Mat(height, width, MatType.CV_8UC3, bgr);
        Cv2.ImEncode(".jpg", mat, out var encoded);
        return encoded;
    }

    private static byte[] BuildMultipartFrame(byte[] jpegBytes, string boundary = "frame")
    {
        var header = Encoding.ASCII.GetBytes(
            $"--{boundary}\r\nContent-Type: image/jpeg\r\nContent-Length: {jpegBytes.Length}\r\n\r\n");
        var trailer = Encoding.ASCII.GetBytes("\r\n");
        var result = new byte[header.Length + jpegBytes.Length + trailer.Length];
        Buffer.BlockCopy(header, 0, result, 0, header.Length);
        Buffer.BlockCopy(jpegBytes, 0, result, header.Length, jpegBytes.Length);
        Buffer.BlockCopy(trailer, 0, result, header.Length + jpegBytes.Length, trailer.Length);
        return result;
    }

    private static byte[] BuildMultipartHeaders(string boundary = "frame") =>
        Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: multipart/x-mixed-replace; boundary={boundary}\r\n" +
            "Connection: close\r\n\r\n");

    private static async Task<Mat?> WaitForFrameAsync(Capture capture, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (capture.IsReady)
            {
                var mat = capture.AcquireRawMat();
                if (mat is not null)
                    return mat;
            }

            await Task.Delay(15);
        }

        return null;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return true;

            await Task.Delay(15);
        }

        return predicate();
    }

    [TestMethod]
    public async Task ConnectAndStreamValidFrames_OverLoopback_UpdatesDiagnostics()
    {
        await using var server = new LoopbackMjpegServer(async (stream, _, ct) =>
        {
            await stream.WriteAsync(BuildMultipartHeaders(), ct);
            var frame = BuildMultipartFrame(BlueJpeg);
            while (!ct.IsCancellationRequested)
            {
                await stream.WriteAsync(frame, ct);
                await stream.FlushAsync(ct);
                await Task.Delay(20, ct);
            }
        });

        var options = new IpCameraCaptureOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            ReadTimeout = TimeSpan.FromSeconds(2),
            FrameTimeout = TimeSpan.FromSeconds(3),
            ChunkBufferSize = 17 // Intentionally tiny to force marker splits across chunk boundaries
        };

        using var capture = new IpCameraCapture(server.Url, NullLogger<IpCameraCapture>.Instance, options);
        Assert.IsTrue(await capture.StartCapture());

        using var frameMat = await WaitForFrameAsync(capture, TimeSpan.FromSeconds(3));
        Assert.IsNotNull(frameMat, "Expected a decoded frame from the loopback MJPEG stream.");
        Assert.AreEqual(32, frameMat.Width);
        Assert.AreEqual(24, frameMat.Height);

        var pixel = frameMat.At<Vec3b>(12, 16);
        Assert.IsTrue(pixel.Item0 > 150 && pixel.Item2 < 80, $"Expected predominantly blue BGR pixel, got ({pixel.Item0},{pixel.Item1},{pixel.Item2}).");

        var diag = capture.GetDiagnostics();
        Assert.AreEqual(CaptureConnectionState.Streaming, diag.State);
        Assert.IsTrue(diag.IsReady);
        Assert.IsTrue(diag.FramesReceived >= 1);
        Assert.IsNotNull(diag.LastFrameReceivedUtc);
        Assert.AreEqual(0, diag.ConsecutiveFailures);
        Assert.AreEqual(0, diag.ReconnectAttempts);
        Assert.IsNull(diag.LastFailureReason);

        Assert.IsTrue(await capture.StopCapture());
        Assert.IsFalse(capture.IsReady);
        Assert.AreEqual(CaptureConnectionState.Stopped, capture.GetDiagnostics().State);
    }

    [TestMethod]
    public async Task StillFace_IdenticalValidFrames_IsNeverLabeledFailed()
    {
        var connections = 0;
        await using var server = new LoopbackMjpegServer(async (stream, _, ct) =>
        {
            Interlocked.Increment(ref connections);
            await stream.WriteAsync(BuildMultipartHeaders(), ct);
            var identicalFrame = BuildMultipartFrame(BlueJpeg);
            while (!ct.IsCancellationRequested)
            {
                await stream.WriteAsync(identicalFrame, ct);
                await stream.FlushAsync(ct);
                await Task.Delay(25, ct);
            }
        });

        var options = new IpCameraCaptureOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
            ReadTimeout = TimeSpan.FromMilliseconds(180),
            FrameTimeout = TimeSpan.FromMilliseconds(260),
            InitialReconnectDelay = TimeSpan.FromMilliseconds(50),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(100)
        };

        using var capture = new IpCameraCapture(server.Url, NullLogger<IpCameraCapture>.Instance, options);
        Assert.IsTrue(await capture.StartCapture());

        // Wait longer than both ReadTimeout and FrameTimeout while streaming identical frames.
        Assert.IsTrue(await WaitUntilAsync(() => capture.FramesReceived >= 12, TimeSpan.FromSeconds(3)));
        await Task.Delay(350);

        var diag = capture.GetDiagnostics();
        Assert.IsTrue(diag.IsReady);
        Assert.AreEqual(CaptureConnectionState.Streaming, diag.State);
        Assert.AreEqual(0, diag.ConsecutiveFailures);
        Assert.AreEqual(0, diag.ReconnectAttempts);
        Assert.IsNull(diag.LastFailureReason);
        Assert.AreEqual(1, Volatile.Read(ref connections), "Healthy still-face stream should never trigger reconnects.");

        await capture.StopCapture();
    }

    [TestMethod]
    public async Task PartialFrameSilentStall_TimesOutAndRecoversWithResumedValidFrame()
    {
        var attemptCount = 0;
        await using var server = new LoopbackMjpegServer(async (stream, attempt, ct) =>
        {
            Interlocked.Increment(ref attemptCount);
            await stream.WriteAsync(BuildMultipartHeaders(), ct);

            if (attempt == 1)
            {
                // Send only the first half of a JPEG (starts with FF D8, no FF D9), then hang silently.
                var partial = BlueJpeg[..(BlueJpeg.Length / 2)];
                await stream.WriteAsync(partial, ct);
                await stream.FlushAsync(ct);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            else
            {
                var resumed = BuildMultipartFrame(GreenJpeg);
                while (!ct.IsCancellationRequested)
                {
                    await stream.WriteAsync(resumed, ct);
                    await stream.FlushAsync(ct);
                    await Task.Delay(25, ct);
                }
            }
        });

        var options = new IpCameraCaptureOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
            ReadTimeout = TimeSpan.FromMilliseconds(180),
            FrameTimeout = TimeSpan.FromMilliseconds(350),
            InitialReconnectDelay = TimeSpan.FromMilliseconds(40),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(120)
        };

        using var capture = new IpCameraCapture(server.Url, NullLogger<IpCameraCapture>.Instance, options);
        Assert.IsTrue(await capture.StartCapture());

        using var recoveredFrame = await WaitForFrameAsync(capture, TimeSpan.FromSeconds(4));
        Assert.IsNotNull(recoveredFrame, "Expected capture to recover from partial-frame stall and decode resumed frame.");
        var pixel = recoveredFrame.At<Vec3b>(12, 16);
        Assert.IsTrue(pixel.Item1 > 150, $"Expected green recovered frame, got BGR ({pixel.Item0},{pixel.Item1},{pixel.Item2}).");

        var diag = capture.GetDiagnostics();
        Assert.AreEqual(CaptureConnectionState.Streaming, diag.State);
        Assert.IsTrue(diag.IsReady);
        Assert.AreEqual(0, diag.ConsecutiveFailures);
        Assert.IsTrue(diag.ReconnectAttempts >= 1);
        Assert.IsNotNull(diag.LastFailureReason);
        StringAssert.Contains(diag.LastFailureReason, "Partial JPEG frame");
        Assert.IsTrue(Volatile.Read(ref attemptCount) >= 2);

        await capture.StopCapture();
    }

    [TestMethod]
    public async Task PartialFrameTrickleStall_ExceedsFrameTimeoutAndRecovers()
    {
        await using var server = new LoopbackMjpegServer(async (stream, attempt, ct) =>
        {
            await stream.WriteAsync(BuildMultipartHeaders(), ct);

            if (attempt == 1)
            {
                // Trickle partial JPEG bytes faster than ReadTimeout so only FrameTimeout catches the stall.
                await stream.WriteAsync(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ct);
                await stream.FlushAsync(ct);

                var trickleByte = new byte[] { 0x11 };
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(35, ct);
                    await stream.WriteAsync(trickleByte, ct);
                    await stream.FlushAsync(ct);
                }
            }
            else
            {
                var resumed = BuildMultipartFrame(RedJpeg);
                while (!ct.IsCancellationRequested)
                {
                    await stream.WriteAsync(resumed, ct);
                    await stream.FlushAsync(ct);
                    await Task.Delay(25, ct);
                }
            }
        });

        var options = new IpCameraCaptureOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
            ReadTimeout = TimeSpan.FromMilliseconds(400),
            FrameTimeout = TimeSpan.FromMilliseconds(220),
            InitialReconnectDelay = TimeSpan.FromMilliseconds(40),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(120)
        };

        using var capture = new IpCameraCapture(server.Url, NullLogger<IpCameraCapture>.Instance, options);
        Assert.IsTrue(await capture.StartCapture());

        using var recovered = await WaitForFrameAsync(capture, TimeSpan.FromSeconds(4));
        Assert.IsNotNull(recovered, "Expected FrameTimeout to break trickle stall and recover on next connection.");
        var pixel = recovered.At<Vec3b>(12, 16);
        Assert.IsTrue(pixel.Item2 > 150, $"Expected red resumed frame, got BGR ({pixel.Item0},{pixel.Item1},{pixel.Item2}).");

        var diag = capture.GetDiagnostics();
        Assert.AreEqual(CaptureConnectionState.Streaming, diag.State);
        Assert.IsTrue(diag.ReconnectAttempts >= 1);
        Assert.IsNotNull(diag.LastFailureReason);
        StringAssert.Contains(diag.LastFailureReason, "Partial JPEG frame");

        await capture.StopCapture();
    }

    [TestMethod]
    public async Task EofMidFrame_ClearsReadyAndRecoversWithResumedValidFrame()
    {
        var allowDrop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawDisconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoopbackMjpegServer(async (stream, attempt, ct) =>
        {
            await stream.WriteAsync(BuildMultipartHeaders(), ct);

            if (attempt == 1)
            {
                await stream.WriteAsync(BuildMultipartFrame(BlueJpeg), ct);
                await stream.FlushAsync(ct);

                // Wait until test has consumed the initial blue frame, then send half a frame and close (EOF).
                await allowDrop.Task.WaitAsync(ct);
                var partial = RedJpeg[..(RedJpeg.Length / 2)];
                await stream.WriteAsync(partial, ct);
                await stream.FlushAsync(ct);
                // Returning closes TCP cleanly -> EOF
            }
            else
            {
                await sawDisconnect.Task.WaitAsync(ct);
                var resumed = BuildMultipartFrame(GreenJpeg);
                while (!ct.IsCancellationRequested)
                {
                    await stream.WriteAsync(resumed, ct);
                    await stream.FlushAsync(ct);
                    await Task.Delay(25, ct);
                }
            }
        });

        var options = new IpCameraCaptureOptions
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
            ReadTimeout = TimeSpan.FromMilliseconds(500),
            FrameTimeout = TimeSpan.FromMilliseconds(800),
            InitialReconnectDelay = TimeSpan.FromMilliseconds(50),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(150)
        };

        using var capture = new IpCameraCapture(server.Url, NullLogger<IpCameraCapture>.Instance, options);
        Assert.IsTrue(await capture.StartCapture());

        using (var firstFrame = await WaitForFrameAsync(capture, TimeSpan.FromSeconds(3)))
        {
            Assert.IsNotNull(firstFrame);
            var firstPixel = firstFrame.At<Vec3b>(12, 16);
            Assert.IsTrue(firstPixel.Item0 > 150, "First frame should be blue.");
        }

        // Trigger EOF mid-frame and verify capture reports disconnected + EOF reason before resuming.
        allowDrop.TrySetResult();
        Assert.IsTrue(
            await WaitUntilAsync(
                () => !capture.IsReady && capture.GetDiagnostics().LastFailureReason?.Contains("EOF", StringComparison.OrdinalIgnoreCase) == true,
                TimeSpan.FromSeconds(3)),
            "Expected capture to detect EOF and clear IsReady.");

        sawDisconnect.TrySetResult();

        using var secondFrame = await WaitForFrameAsync(capture, TimeSpan.FromSeconds(3));
        Assert.IsNotNull(secondFrame, "Expected capture to reconnect and emit resumed frame after EOF.");
        var resumedPixel = secondFrame.At<Vec3b>(12, 16);
        Assert.IsTrue(resumedPixel.Item1 > 150, $"Expected green resumed frame after EOF, got BGR ({resumedPixel.Item0},{resumedPixel.Item1},{resumedPixel.Item2}).");

        var diag = capture.GetDiagnostics();
        Assert.AreEqual(CaptureConnectionState.Streaming, diag.State);
        Assert.AreEqual(0, diag.ConsecutiveFailures);
        Assert.IsTrue(diag.ReconnectAttempts >= 1);

        await capture.StopCapture();
    }

    [TestMethod]
    public async Task InvalidUrl_FailsFastWithFaultedDiagnostics_AndRedactsCredentialsInDiagnostics()
    {
        using var invalidCapture = new IpCameraCapture("not-a-valid-url", NullLogger<IpCameraCapture>.Instance);
        Assert.IsFalse(await invalidCapture.StartCapture());

        var invalidDiag = invalidCapture.GetDiagnostics();
        Assert.AreEqual(CaptureConnectionState.Faulted, invalidDiag.State);
        Assert.IsFalse(invalidDiag.IsReady);
        Assert.IsNotNull(invalidDiag.LastFailureReason);

        using var authCapture = new IpCameraCapture("http://camuser:secretpass@127.0.0.1:8080/stream", NullLogger<IpCameraCapture>.Instance);
        var authDiag = authCapture.GetDiagnostics();
        Assert.IsFalse(authDiag.Source.Contains("secretpass", StringComparison.Ordinal));
        Assert.IsFalse(authDiag.Source.Contains("camuser", StringComparison.Ordinal));
        StringAssert.Contains(authDiag.Source, "127.0.0.1:8080/stream");
    }

    [TestMethod]
    public async Task OversizedAndCorruptFrames_AreDiscardedWithoutCrashingAndNextValidFrameDecodes()
    {
        await using var server = new LoopbackMjpegServer(async (stream, _, ct) =>
        {
            await stream.WriteAsync(BuildMultipartHeaders(), ct);

            // 1. Oversized frame exceeding MaxFrameBufferSize (no EOI within limit).
            var oversized = new byte[5000];
            oversized[0] = 0xFF;
            oversized[1] = 0xD8;
            Array.Fill(oversized, (byte)0x42, 2, oversized.Length - 2);
            await stream.WriteAsync(oversized, ct);

            // 2. Corrupt short JPEG (SOI + invalid payload + EOI).
            await stream.WriteAsync(new byte[] { 0xFF, 0xD8, 0x01, 0x02, 0x03, 0xFF, 0xD9 }, ct);

            // 3. Valid JPEG frame.
            var valid = BuildMultipartFrame(GreenJpeg);
            while (!ct.IsCancellationRequested)
            {
                await stream.WriteAsync(valid, ct);
                await stream.FlushAsync(ct);
                await Task.Delay(25, ct);
            }
        });

        var options = new IpCameraCaptureOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            ReadTimeout = TimeSpan.FromSeconds(2),
            FrameTimeout = TimeSpan.FromSeconds(3),
            MaxFrameBufferSize = Math.Max(4096, GreenJpeg.Length + 512)
        };

        using var capture = new IpCameraCapture(server.Url, NullLogger<IpCameraCapture>.Instance, options);
        Assert.IsTrue(await capture.StartCapture());

        using var frame = await WaitForFrameAsync(capture, TimeSpan.FromSeconds(3));
        Assert.IsNotNull(frame, "Valid frame following oversized and corrupt frames should decode cleanly.");
        Assert.AreEqual(32, frame.Width);
        Assert.AreEqual(24, frame.Height);

        var diag = capture.GetDiagnostics();
        Assert.IsTrue(diag.DecodeErrors >= 2, $"Expected >= 2 recorded decode/framing errors, got {diag.DecodeErrors}.");
        Assert.AreEqual(CaptureConnectionState.Streaming, diag.State);

        await capture.StopCapture();
    }

    [TestMethod]
    public async Task BurstPublishesNewestFrameAndStopCancelsPendingReadBeforeRestart()
    {
        await using var server = new LoopbackMjpegServer(async (stream, attempt, ct) =>
        {
            await stream.WriteAsync(BuildMultipartHeaders(), ct);
            byte[] burst = [.. BuildMultipartFrame(BlueJpeg), .. BuildMultipartFrame(attempt == 1 ? RedJpeg : GreenJpeg)];
            await stream.WriteAsync(burst, ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });

        using var capture = new IpCameraCapture(server.Url, NullLogger<IpCameraCapture>.Instance);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            Assert.IsTrue(await capture.StartCapture());
            Assert.IsTrue(await capture.StartCapture());
            var expectedChannel = cycle == 0 ? 2 : 1;
            // TCP can split the burst arbitrarily. Only require the last frame to survive.
            Assert.IsTrue(await WaitUntilAsync(() =>
            {
                using var frame = capture.AcquireRawMat();
                if (frame == null) return false;
                var pixel = frame.At<Vec3b>(12, 16);
                return (expectedChannel == 2 ? pixel.Item2 : pixel.Item1) > 150;
            }, TimeSpan.FromSeconds(3)));
            Assert.IsTrue(await capture.StopCapture().WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.IsFalse(capture.IsReady);
            Assert.IsNull(capture.AcquireRawMat());
        }
    }

    private sealed class LoopbackMjpegServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _attemptCounter;

        public string Url { get; }

        public LoopbackMjpegServer(Func<NetworkStream, int, CancellationToken, Task> handleClient)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/stream";
            _acceptLoop = Task.Run(() => AcceptLoopAsync(handleClient, _cts.Token));
        }

        private async Task AcceptLoopAsync(Func<NetworkStream, int, CancellationToken, Task> handleClient, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }

                var attempt = Interlocked.Increment(ref _attemptCounter);
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var netStream = client.GetStream())
                    {
                        try
                        {
                            // Drain HTTP request headers before responding.
                            var requestBuf = new byte[2048];
                            var total = 0;
                            while (total < requestBuf.Length)
                            {
                                var n = await netStream.ReadAsync(requestBuf.AsMemory(total, requestBuf.Length - total), ct);
                                if (n == 0)
                                    return;
                                total += n;
                                if (Encoding.ASCII.GetString(requestBuf, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
                                    break;
                            }

                            await handleClient(netStream, attempt, ct);
                        }
                        catch
                        {
                            // Expected when client disconnects or test shuts server down.
                        }
                    }
                }, CancellationToken.None);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
            }

            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }
}
