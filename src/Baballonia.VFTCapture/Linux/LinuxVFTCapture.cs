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
    private static readonly LinuxTrackerPower Power = new();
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
        var address = Source;
        void SetPower(bool active) => SetTrackerState(address, active);
        var registered = false;
        try
        {
            if (_stopRequested) return;
            Power.BeginCapture(address, SetPower);
            registered = true;
            if (_stopRequested) return;
            using var device = Device.Connect(address);
            if (device == null || _stopRequested) return;
            device.StartCapture();
            var pix = device.CurrentFormat.pix;
            if (pix.width < VFTCommon.TrackingWidth)
                throw new InvalidDataException("VFT frame is narrower than the tracking region.");
            var stride = Math.Max(pix.bytesperline, pix.width * 2L);
            var height = checked((int)pix.height);
            var minLength = stride * pix.height;
            using var processor = new VFTCommon.FrameProcessor();
            var extracted = false;

            void Decode(IntPtr data, int length)
            {
                if (length < minLength) return;
                processor.Extract(data, height, stride);
                extracted = true;
            }

            IsReady = true;
            opened.TrySetResult(true);
            Action<IntPtr, int> process = Decode;
            while (!_stopRequested)
            {
                extracted = false;
                device.ReadLatestFrame(process, 100);
                if (extracted && !_stopRequested)
                {
                    SetRawMat(processor.Finish());
                }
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
            if (registered) Power.EndCapture(address, SetPower);
        }
    }

    private void SetTrackerState(string address, bool setActive)
    {
        try
        {
            // Leverage IDisposable for GC-less release of handle.
            using var device = new LinuxUsbCommunicator(Logger, address);
            if (!device.IsValid)
                throw new NullReferenceException();

            device.SetState(setActive);
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Failed to set VFT tracker state on {Address}", address);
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

// USB power changes span multiple commands and can outlast StopCapture's bounded Join.
// A previous reader must not switch off a replacement using the same video device.
internal sealed class LinuxTrackerPower
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _readers = new();

    public void BeginCapture(string source, Action<bool> setState)
    {
        lock (_gate)
        {
            setState(true);
            _readers[source] = _readers.GetValueOrDefault(source) + 1;
        }
    }

    public void EndCapture(string source, Action<bool> setState)
    {
        lock (_gate)
        {
            if (--_readers[source] != 0) return;
            _readers.Remove(source);
            setState(false);
        }
    }
}
