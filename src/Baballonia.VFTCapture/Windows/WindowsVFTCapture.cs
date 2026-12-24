using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.VFTCapture.Windows;

/// <summary>
/// Vive Facial Tracker camera capture
/// </summary>
public sealed class WindowsVftCapture(string source, ILogger logger) : Capture(source, logger)
{
    private static readonly TrackerPower Power = new(
        () => WindowsUsbCommunicator.activate_tracker(0),
        () => WindowsUsbCommunicator.deactivate_tracker(0));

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
        var registered = false;
        try
        {
            Power.BeginCapture();
            registered = true;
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
                        var frame = processor.Process(original.Data, 400, 400 * 2);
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
            if (registered)
            {
                try { Power.EndCapture(); }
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

// blluc controls one tracker globally. A stopped MSMF reader can outlive the
// bounded Join and finish after its replacement has already started.
internal sealed class TrackerPower(Func<bool> enable, Action disable)
{
    private readonly Lock _gate = new();
    private int _readers;
    private bool _activated;

    public void BeginCapture()
    {
        lock (_gate)
        {
            // Retry activation on every open, including after a USB reconnect.
            _activated |= enable();
            _readers++;
        }
    }

    public void EndCapture()
    {
        lock (_gate)
        {
            if (--_readers != 0 || !_activated) return;
            _activated = false;
            disable();
        }
    }
}
