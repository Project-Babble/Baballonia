using Baballonia.VFTCapture.Linux.V4L2;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.VFTCapture.Linux;

/// <summary>
/// Vive Facial Tracker camera capture
/// </summary>
public sealed class LinuxVftCapture(string source, ILogger logger) : Capture(source, logger)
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
        try
        {
            SetTrackerState(true);
            using var device = Device.Connect(Source);
            if (device == null || _stopRequested) return;
            device.StartCapture();
            var pix = device.CurrentFormat.pix;
            if (pix.width < VFTCommon.TrackingWidth)
                throw new InvalidDataException("VFT frame is narrower than the tracking region.");
            var stride = Math.Max(pix.bytesperline, pix.width * 2L);
            using var processor = new VFTCommon.FrameProcessor();

            void Decode(IntPtr data, int length)
            {
                if (length < stride * pix.height) return;
                SetRawMat(processor.Process(data, (int)pix.height, stride));
            }

            IsReady = true;
            opened.TrySetResult(true);
            Action<IntPtr, int> process = Decode;
            while (!_stopRequested)
                device.ReadLatestFrame(process, 100);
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
            SetTrackerState(false);
        }
    }

    private void SetTrackerState(bool setActive)
    {
        try
        {
            // Leverage IDisposable for GC-less release of handle.
            using var device = new LinuxUsbCommunicator(Logger, Source);
            if (!device.IsValid)
                throw new NullReferenceException();

            device.SetState(setActive);
        }
        catch(Exception e)
        {
            Logger.LogError(e.Message);
        }
    }

    public override Task<bool> StopCapture()
    {
        lock (_lifecycle)
        {
            _stopRequested = true;
            IsReady = false;
            return Task.FromResult(_reader == null || _reader.Join(250));
        }
    }

    public override void Dispose()
    {
        if (!_stopRequested) StopCapture();
        base.Dispose();
    }
}
