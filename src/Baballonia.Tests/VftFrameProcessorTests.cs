using Baballonia.VFTCapture;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests;

[TestClass]
public class VftFrameProcessorTests
{
    [TestMethod]
    [DataRow(400, 400, 0)]
    [DataRow(640, 480, 16)]
    public void CroppedConversionMatchesFullFrameAndPreservesPreviousResult(int width, int height, int padding)
    {
        using var storage = new Mat(height, width + padding, MatType.CV_8UC2);
        Cv2.Randu(storage, Scalar.All(0), Scalar.All(256));
        using var input = storage.ColRange(0, width);
        using var gray = input.CvtColor(ColorConversionCodes.YUV2GRAY_Y422);
        using var region = gray.ColRange(0, 200);
        using var resized = region.Resize(VFTCommon.ImageSize);
        using var blurred = resized.GaussianBlur(VFTCommon.GaussianBlurSize, 0);
        using var expected = blurred.LUT(VFTCommon.Lut);

        using var processor = new VFTCommon.FrameProcessor();
        using var first = processor.Process(input.Data, height, input.Step());
        storage.SetTo(Scalar.All(0));
        using var second = processor.Process(input.Data, height, input.Step());

        Assert.AreEqual(0.0, Cv2.Norm(expected, first, NormTypes.INF));
        Assert.AreEqual(0, Cv2.CountNonZero(second));
    }
}
