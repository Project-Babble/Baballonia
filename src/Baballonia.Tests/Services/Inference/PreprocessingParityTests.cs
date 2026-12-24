using System;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Models;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class PreprocessingParityTests
{
    [TestMethod]
    [DataRow(128, 128, 128, 128, 0)]
    [DataRow(224, 224, 224, 224, 0)]
    [DataRow(19, 17, 19, 17, 0)] // Complete byte range plus a partial vector.
    [DataRow(19, 17, 19, 17, 3)] // Non-contiguous ROI.
    [DataRow(19, 17, 11, 9, 3)]
    public void GrayInputMatchesOpenCv(int width, int height, int outputWidth, int outputHeight, int padding)
    {
        using var source = new Mat(height, width + padding, MatType.CV_8UC1);
        var pixels = source.AsSpan<byte>();
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i % 256);
        using var roi = new Mat(source, new Rect(padding, 0, width, height));
        using var normalized = new Mat();
        roi.ConvertTo(normalized, MatType.CV_32FC1, 1f / 255f);
        using var expected = new Mat();
        Cv2.Resize(normalized, expected, new Size(outputWidth, outputHeight));

        var tensor = new DenseTensor<float>([1, 1, outputHeight, outputWidth]);
        new MatToFloatTensorConverter().Convert(roi, tensor);
        CollectionAssert.AreEqual(expected.AsSpan<float>().ToArray(), tensor.Buffer.ToArray());
    }

    [TestMethod]
    public void EyeCropsStayRelativeToEachHalfOnOddWidthFrames()
    {
        using var source = new Mat(12, 33, MatType.CV_8UC1);
        var pixels = source.AsSpan<byte>();
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i % 256);

        using var dual = new DualImageTransformer();
        dual.LeftTransformer.TargetSize = dual.RightTransformer.TargetSize = new Size(9, 7);
        // The left crop is valid for the full frame but extends beyond its half.
        dual.LeftTransformer.Transformation = new CameraSettings(Camera.Left, new RegionOfInterest(13, 1, 6, 5));
        dual.RightTransformer.Transformation = new CameraSettings(Camera.Right, new RegionOfInterest(10, 7, 6, 5));
        using var actual = dual.Apply(source);
        Assert.IsNotNull(actual);
        using var left = new Mat(source, new Rect(0, 0, 16, 12));
        using var right = new Mat(source, new Rect(16, 0, 16, 12));
        using var expectedLeft = dual.LeftTransformer.Apply(left);
        using var expectedRight = dual.RightTransformer.Apply(right);
        Assert.IsNotNull(expectedLeft);
        Assert.IsNotNull(expectedRight);
        using var expected = new Mat();
        Cv2.Merge([expectedLeft, expectedRight], expected);
        Assert.AreEqual(0d, Cv2.Norm(expected, actual, NormTypes.INF));
    }
}
