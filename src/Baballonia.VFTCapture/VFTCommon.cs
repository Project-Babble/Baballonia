using OpenCvSharp;

namespace Baballonia.VFTCapture;

public static class VFTCommon
{
    public static readonly Mat Lut;
    internal const int TrackingWidth = 200;
    public static readonly OpenCvSharp.Range ColumnRange = new(0, TrackingWidth);
    public static readonly Size ImageSize = new(400, 400);
    public static readonly Size GaussianBlurSize = new(5, 5);
    public static readonly double InvGamma = 1.0 / 2.5;

    static VFTCommon()
    {
        Lut = new Mat(new Size(1, 256), MatType.CV_8U);
        for (var i = 0; i <= 255; i++)
        {
            Lut.Set(i, (byte)(Math.Pow(i / 2048.0, InvGamma) * 255.0));
        }
    }

    // Keep intermediate buffers local to one stream. Only the LUT result leaves the reader.
    internal sealed class FrameProcessor : IDisposable
    {
        private readonly Mat _gray = new();
        private readonly Mat _resized = new();
        private readonly Mat _blurred = new();

        public Mat Process(IntPtr data, int height, long stride)
        {
            // Only the first 200 columns are used. Keep the original row stride so the
            // conversion can skip the rest of each packed frame, including driver padding.
            using var cropped = Mat.FromPixelData(height, TrackingWidth, MatType.CV_8UC2, data, stride);
            Cv2.CvtColor(cropped, _gray, ColorConversionCodes.YUV2GRAY_Y422);
            Cv2.Resize(_gray, _resized, ImageSize);
            Cv2.GaussianBlur(_resized, _blurred, GaussianBlurSize, 0);
            return _blurred.LUT(Lut);
        }

        public void Dispose()
        {
            _gray.Dispose();
            _resized.Dispose();
            _blurred.Dispose();
        }
    }
}
