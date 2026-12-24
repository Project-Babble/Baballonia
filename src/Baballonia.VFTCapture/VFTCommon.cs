using OpenCvSharp;

namespace Baballonia.VFTCapture;

public static class VFTCommon
{
    public static readonly Mat Lut;
    public static readonly OpenCvSharp.Range ColumnRange = new(0, 200);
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

        public Mat Process(Mat yuyv)
        {
            Cv2.CvtColor(yuyv, _gray, ColorConversionCodes.YUV2GRAY_Y422);
            using var cropped = _gray.ColRange(ColumnRange);
            Cv2.Resize(cropped, _resized, ImageSize);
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
