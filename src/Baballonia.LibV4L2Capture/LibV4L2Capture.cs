using Baballonia.LibV4L2Capture.V4L2;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.LibV4L2Capture;

public sealed class LibV4L2Capture(string source, ILogger<LibV4L2Capture> logger) : Capture(source, logger)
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
            _reader = new Thread(() => ReadFrames(opened)) { IsBackground = true, Name = "V4L2 capture" };
            _reader.Start();
            return opened.Task;
        }
    }

    private void ReadFrames(TaskCompletionSource<bool> opened)
    {
        try
        {
            using var device = Device.Connect(Source);
            if (device == null || _stopRequested) return;
            device.StartCapture();
            var pix = device.CurrentFormat.pix;
            var stride = Math.Max(pix.bytesperline, pix.width * 2L);

            void Decode(IntPtr data, int length)
            {
                Mat frame;
                if (device.PixelFormat == v4l2_pix_fmt.V4L2_PIX_FMT_MJPEG)
                {
                    using var jpeg = Mat.FromPixelData(1, length, MatType.CV_8UC1, data);
                    frame = Cv2.ImDecode(jpeg, ImreadModes.Grayscale);
                }
                else
                {
                    if (length < stride * pix.height) return;
                    using var yuyv = Mat.FromPixelData((int)pix.height, (int)pix.width, MatType.CV_8UC2, data, stride);
                    frame = yuyv.CvtColor(ColorConversionCodes.YUV2GRAY_YUY2);
                }

                if (frame.Empty()) frame.Dispose();
                else SetRawMat(frame);
            }

            IsReady = true;
            opened.TrySetResult(true);
            Action<IntPtr, int> process = Decode;
            while (!_stopRequested)
                device.ReadLatestFrame(process, 100);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "V4L2 capture failed");
        }
        finally
        {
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
            return Task.FromResult(_reader == null || _reader.Join(250));
        }
    }

    public override void Dispose()
    {
        if (!_stopRequested) StopCapture();
        base.Dispose();
    }
}
