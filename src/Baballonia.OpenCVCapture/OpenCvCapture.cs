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
    private Thread? _reader;
    private volatile bool _stopRequested;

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
            opened.TrySetResult(true);
            while (!_stopRequested)
            {
                // Reuse the empty destination while disconnected. A successful hand-off
                // gives the consumer exclusive ownership and requires a new destination.
                frame ??= new Mat();
                try
                {
                    if (capture.Read(frame) && !frame.Empty() && !_stopRequested)
                    {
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
                IsReady = false;
                if (!_stopRequested) Thread.Sleep(10); // A disconnected camera can fail immediately.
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
            IsReady = false;
            // Native drivers can block indefinitely. The background reader closes the handle on exit.
            return Task.FromResult(_reader == null || _reader.Join(250));
        }
    }

    public override void Dispose()
    {
        if (!_stopRequested) StopCapture();
        base.Dispose();
    }
}
