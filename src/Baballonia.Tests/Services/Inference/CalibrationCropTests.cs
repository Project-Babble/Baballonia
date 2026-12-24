using Baballonia.Helpers;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class CalibrationCropTests
{
    [TestMethod]
    [DataRow(Camera.Face)]
    [DataRow(Camera.Left)]
    [DataRow(Camera.Right)]
    public void EntireFrameUsesTheAlreadySeparatedPreview(Camera camera)
    {
        var crop = new CropManager { MaxSize = new CameraSize { Width = 640, Height = 320 } };
        crop.SelectEntireFrame(camera);
        Assert.AreEqual(new RegionOfInterest(0, 0, 640, 320), crop.CropZone);
    }

    [TestMethod]
    [DataRow(0, 2, 8, 4)]
    [DataRow(4, 0, 4, 6)]
    public void FaceCalibrationUsesTheSelectedEdgeToEdgeBand(int x, int y, int width, int height)
    {
        using var frame = new Mat(6, 8, MatType.CV_8UC1, Scalar.All(0));
        using var selection = new Mat(frame, new Rect(x, y, width, height));
        selection.SetTo(Scalar.All(255));
        using var transformer = new ImageTransformer
        {
            Transformation = new CameraSettings(Camera.Face, new RegionOfInterest(x, y, width, height)),
            TargetSize = new Size(width, height)
        };

        using var result = transformer.Apply(frame);
        Assert.IsNotNull(result);
        Assert.AreEqual(0d, Cv2.Norm(selection, result, NormTypes.INF));
    }

    [TestMethod]
    public void EyeCalibrationKeepsFullWidthAndFullHeightSelectionsRelativeToEachEye()
    {
        using var frame = new Mat(6, 16, MatType.CV_8UC1, Scalar.All(0));
        using var left = new Mat(frame, new Rect(0, 2, 8, 4));
        using var right = new Mat(frame, new Rect(12, 0, 4, 6));
        left.SetTo(Scalar.All(80));
        right.SetTo(Scalar.All(150));
        using var transformer = new DualImageTransformer();
        transformer.LeftTransformer.TargetSize = transformer.RightTransformer.TargetSize = new Size(4, 4);
        transformer.LeftTransformer.Transformation = new CameraSettings(Camera.Left, new RegionOfInterest(0, 2, 8, 4));
        transformer.RightTransformer.Transformation = new CameraSettings(Camera.Right, new RegionOfInterest(4, 0, 4, 6));

        using var result = transformer.Apply(frame);
        Assert.IsNotNull(result);
        using var expected = new Mat(4, 4, MatType.CV_8UC2, new Scalar(80, 150));
        Assert.AreEqual(0d, Cv2.Norm(expected, result, NormTypes.INF));
    }
}
