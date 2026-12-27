using Baballonia.SDK;
using Baballonia.Services.Inference.Enums;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services.Inference.VideoSources;

public class SingleCameraSource : IVideoSource
{
    private ILogger _logger;
    public Size CameraSize;
    private string _cameraAddress;
    private readonly Capture _capture;
    private readonly WaitHandle[] _frameHandles;
    private int _disposed;

    public SingleCameraSource(
        ILogger logger,
        Capture capture,
        string cameraAddress)
    {
        _logger = logger;
        _capture = capture;
        _frameHandles = [capture.FrameWaitHandle];
        _cameraAddress = cameraAddress;
        CameraSize = new Size(0, 0);
    }

    internal bool HasPendingFrame => _capture.HasPendingFrame;

    internal void ReleaseFrame(Mat frame) => _capture.RecycleRawMat(frame);

    public WaitHandle[] GetFrameWaitHandles() =>
        Volatile.Read(ref _disposed) == 0 && !_capture.IsDisposed ? _frameHandles : [];

    public CaptureDiagnostics GetDiagnostics() => _capture.GetDiagnostics();

    public Task<bool> StartAsync() => _capture.StartCapture();
    public bool Start() => StartAsync().GetAwaiter().GetResult();
    public bool Stop() => _capture.StopCapture().GetAwaiter().GetResult();

    /// <summary>
    /// Captures Image and transforms it to target colorspace
    /// </summary>
    /// <param name="color">colorspace to which captured image would be transformed, uses captured image colorspace by default.</param>
    /// <returns>captured image</returns>
    public Mat? GetFrame(ColorType? color = null)
    {
        _capture.SetPreferGrayscale(color == ColorType.Gray8);

        // Drain the slot even if capture became unavailable after publishing its last frame.
        var rawMat = _capture.AcquireRawMat();
        if (rawMat == null)
            return null;

        if (!_capture.IsReady || rawMat.Empty())
        {
            rawMat.Dispose();
            return null;
        }

        CameraSize = rawMat.Size();
        if (color == null) return rawMat;

        var grayscale = rawMat.Channels() == 1;
        if (color == (grayscale ? ColorType.Gray8 : ColorType.Bgr24))
            return rawMat;

        try
        {
            return rawMat.CvtColor(
                grayscale
                    ? color switch
                    {
                        ColorType.Bgr24 => ColorConversionCodes.GRAY2BGR,
                        ColorType.Rgb24 => ColorConversionCodes.GRAY2RGB,
                        ColorType.Rgba32 => ColorConversionCodes.GRAY2RGBA,
                    }
                    : color switch
                    {
                        ColorType.Gray8 => ColorConversionCodes.BGR2GRAY,
                        ColorType.Rgb24 => ColorConversionCodes.BGR2RGB,
                        ColorType.Rgba32 => ColorConversionCodes.BGR2RGBA,
                    });
        }
        finally
        {
            _capture.RecycleRawMat(rawMat);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            Stop();
        }
        finally
        {
            _capture.Dispose();
        }
    }
}
