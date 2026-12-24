using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.VFTCapture.Windows;

/// <summary>
/// Vive Facial Tracker camera capture
/// </summary>
public sealed class WindowsVftCapture(string source, ILogger logger) : Capture(source, logger)
{
    private readonly object _lifecycle = new();
    private Thread? _reader;
    private volatile bool _stopRequested;

    public override Task<bool> StartCapture()
    {
        lock (_lifecycle)
        {
            if (IsDisposed) return Task.FromResult(false);
            if (_reader?.IsAlive == true) return Task.FromResult(IsReady);
            _stopRequested = false;
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _reader = new Thread(() => ReadFrames(opened)) { IsBackground = true, Name = "VFT capture" };
            _reader.Start();
            return opened.Task;
        }
    }

    private void ReadFrames(TaskCompletionSource<bool> opened)
    {
        var activated = false;
        try
        {
            activated = WindowsUsbCommunicator.activate_tracker(0);
            if (_stopRequested) return;
            using var capture = int.TryParse(Source, out var index)
                ? VideoCapture.FromCamera(index, VideoCaptureAPIs.MSMF)
                : new VideoCapture(Source);
            if (_stopRequested || !capture.IsOpened()) return;
            capture.ConvertRgb = false;

            using var original = new Mat();
            using var processor = new VFTCommon.FrameProcessor();
            opened.TrySetResult(true);
            while (!_stopRequested)
            {
                try
                {
                    if (capture.Read(original) && original.IsContinuous() &&
                        original.Total() * original.ElemSize() >= 400 * 400 * 2 && !_stopRequested)
                    {
                        using var yuyv = Mat.FromPixelData(400, 400, MatType.CV_8UC2, original.Data);
                        var frame = processor.Process(yuyv);
                        IsReady = true;
                        SetRawMat(frame);
                        continue;
                    }
                }
                catch (OpenCVException ex)
                {
                    if (IsReady) Logger.LogWarning(ex, "VFT camera read failed");
                }
                IsReady = false;
                if (!_stopRequested) Thread.Sleep(10);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "VFT capture failed");
        }
        finally
        {
            IsReady = false;
            ClearRawMat();
            opened.TrySetResult(false);
            if (activated)
            {
                try { WindowsUsbCommunicator.deactivate_tracker(0); }
                catch (Exception ex) { Logger.LogWarning(ex, "Failed to deactivate VFT"); }
            }
        }
    }

    public override Task<bool> StopCapture()
    {
        lock (_lifecycle)
        {
            _stopRequested = true;
            IsReady = false;
            // Only the reader may release the native handle, even if a driver blocks on Read.
            return Task.FromResult(_reader == null || _reader.Join(250));
        }
    }

    public override void Dispose()
    {
        if (!_stopRequested) StopCapture();
        base.Dispose();
    }
}
