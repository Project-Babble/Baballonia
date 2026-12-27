using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.OpenCVCapture;

/// <summary>
/// Wrapper class for OpenCV
/// </summary>
public sealed class OpenCvCapture(string source, ILogger<OpenCvCapture> logger) : Capture(source, logger)
{
    private static readonly VideoCaptureAPIs PreferredBackend;
    private readonly object _lifecycle = new();
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private Thread? _reader;
    private volatile bool _stopRequested;

    protected override bool EnableMatRecycling => true;

    static OpenCvCapture()
    {
        // Choose the most appropriate backend based on the detected OS
        // This is needed to handle concurrent camera access
        if (OperatingSystem.IsWindows())
        {
            PreferredBackend = VideoCaptureAPIs.DSHOW;
        }
        else if (OperatingSystem.IsLinux())
        {
            PreferredBackend = VideoCaptureAPIs.GSTREAMER;
        }
        else if (OperatingSystem.IsMacOS())
        {
            PreferredBackend = VideoCaptureAPIs.AVFOUNDATION;
        }
        else
        {
            // Fallback to ANY which lets OpenCV choose
            PreferredBackend = VideoCaptureAPIs.ANY;
        }
    }

    public override Task<bool> StartCapture()
    {
        lock (_lifecycle)
        {
            if (IsDisposed) return Task.FromResult(false);
            if (_reader?.IsAlive == true) return Task.FromResult(IsReady);
            _stopRequested = false;
            _stopSignal.Reset();
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _reader = new Thread(() => ReadFrames(opened)) { IsBackground = true, Name = "OpenCV capture" };
            _reader.Start();
            return opened.Task;
        }
    }

    private void ReadFrames(TaskCompletionSource<bool> opened)
    {
        // The reader owns the handle, including release. Never race a blocked native Read with Dispose.
        Mat? frame = null;
        try
        {
            const string prefix = "/dev/video";
            var local = int.TryParse(Source, out var index) ||
                        (Source.StartsWith(prefix, StringComparison.Ordinal) &&
                         int.TryParse(Source.AsSpan(prefix.Length), out index));
            using var capture = local
                ? VideoCapture.FromCamera(index, PreferredBackend)
                : new VideoCapture(Source);
            if (_stopRequested || (local && !capture.IsOpened())) return;

            // Some streaming sources only start delivering after the first Read.
            capture.ConvertRgb = true;
            capture.BufferSize = 1;
            opened.TrySetResult(true);

            const int initialBackoffMs = 10;
            const int maxBackoffMs = 250;
            var backoffMs = initialBackoffMs;
            while (!_stopRequested)
            {
                // Reuse an empty or recycled destination when available. A successful hand-off
                // gives the consumer exclusive ownership until recycled back.
                frame ??= RentRecycledMat() ?? new Mat();
                try
                {
                    if (capture.Read(frame) && !frame.Empty() && !_stopRequested)
                    {
                        backoffMs = initialBackoffMs;
                        IsReady = true;
                        SetRawMat(frame);
                        frame = null;
                        continue;
                    }
                }
                catch (OpenCVException ex)
                {
                    if (IsReady) Logger.LogWarning(ex, "Camera read failed");
                }

                if (IsReady)
                {
                    IsReady = false;
                    ClearRawMat();
                }

                if (!_stopRequested)
                {
                    try
                    {
                        _stopSignal.Wait(backoffMs);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    backoffMs = Math.Min(maxBackoffMs, backoffMs * 2);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "OpenCV capture failed");
        }
        finally
        {
            frame?.Dispose();
            IsReady = false;
            ClearRawMat();
            opened.TrySetResult(false);
        }
    }

    public override Task<bool> StopCapture()
    {
        lock (_lifecycle)
        {
            _stopRequested = true;
            _stopSignal.Set();
            IsReady = false;
            // Native drivers can block indefinitely. The background reader closes the handle on exit.
            return Task.FromResult(_reader == null || _reader.Join(250));
        }
    }

    public override void Dispose()
    {
        if (!_stopRequested) StopCapture();
        lock (_lifecycle)
        {
            if (_reader?.IsAlive != true)
            {
                _stopSignal.Dispose();
            }
        }
        base.Dispose();
    }
}
