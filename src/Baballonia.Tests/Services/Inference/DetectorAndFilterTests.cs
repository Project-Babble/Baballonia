using System;
using System.Collections.Generic;
using System.Linq;
using Baballonia.Services.Inference.Filters;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using Detector = Baballonia.FastCorruptionDetector.FastCorruptionDetector;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class DetectorAndFilterTests
{
    [TestMethod]
    public void RowReductionMatchesIndividualRowMeansAndAdaptiveClassification()
    {
        const int window = 23;
        const double threshold = 0.022669;
        using var detector = new Detector(threshold, adaptationWindow: window);
        var history = new Queue<double>();
        var random = new Random(31415);
        int detected = 0;
        for (int index = 0; index < 60; index++)
        {
            // Vary resolution and stride while reusing the same detector.
            var type = (index % 3) switch
            {
                0 => MatType.CV_8UC1,
                1 => MatType.CV_8UC3,
                _ => MatType.CV_8UC4
            };
            int rows = 31 + index % 7;
            var pixels = new byte[rows * 327 * type.Channels];
            random.NextBytes(pixels);
            using var source = Mat.FromPixelData(rows, 327, type, pixels);
            using var image = source[new Rect(2, 0, 319, source.Rows)];
            if (index % 5 == 0)
            {
                using var stripe = image.Row(10);
                stripe.SetTo(Scalar.All(255));
            }

            var metric = ReferenceMetric(image);
            history.Enqueue(metric);
            if (history.Count > window)
                history.Dequeue();
            double expectedThreshold = threshold;
            if (history.Count >= 20)
            {
                var median = history.Order().ElementAt(history.Count / 2);
                var mad = history.Select(v => Math.Abs(v - median)).Order().ElementAt(history.Count / 2);
                expectedThreshold = Math.Clamp(median + 3 * mad, threshold * 0.5, threshold * 3);
            }

            var result = detector.IsCorrupted(image);
            Assert.AreEqual(metric, result.metricValue, 1e-7);
            Assert.AreEqual(expectedThreshold, result.thresholdUsed, 1e-7);
            Assert.AreEqual(metric > expectedThreshold, result.isCorrupted);
            if (result.isCorrupted)
                detected++;
        }
        Assert.IsTrue(detected > 0 && detected < 60);
        Assert.AreEqual(41, detector.GetStats().ThresholdUpdates);
    }

    private static double ReferenceMetric(Mat image)
    {
        using var gray = new Mat();
        if (image.Channels() == 3)
            Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        else
            image.CopyTo(gray);
        using var normalized = new Mat();
        gray.ConvertTo(normalized, MatType.CV_32F, 1.0 / 255);
        var means = new double[normalized.Rows];
        for (int i = 0; i < means.Length; i++)
        {
            using var row = normalized.Row(i);
            means[i] = Cv2.Mean(row).Val0;
        }
        var differences = means.Skip(1).Zip(means, (next, previous) => next - previous).ToArray();
        double mean = differences.Average();
        return Math.Sqrt(differences.Average(d => Math.Pow(d - mean, 2)));
    }

    [TestMethod]
    public void EmptyOrShortFramesHaveZeroVarianceAndFixedThreshold()
    {
        using var detector = new Detector(useAdaptive: false);
        for (int i = 0; i < 30; i++)
        {
            using var frame = new Mat(i % 3, 11, MatType.CV_8UC1, Scalar.All(90));
            Assert.AreEqual((false, 0d, 0.022669), detector.IsCorrupted(frame));
        }
    }

    [TestMethod]
    public void OneEuroPreservesIndependentChannelsAndEarlierResults()
    {
        var filter = new OneEuroFilter([0f, 0f, 0f], minCutoff: 0.5f, beta: 3f);
        float[] input = [1f, -1f, 0f];
        var first = filter.Filter(input);
        var copy = (float[])first.Clone();
        Assert.AreEqual(-first[0], first[1]);
        Assert.IsTrue(first[0] is > 0f and <= 1f);
        Assert.AreEqual(0f, first[2]);
        var second = filter.Filter([0f, 0f, 1f]);
        Assert.AreEqual(-second[0], second[1]);
        Assert.IsTrue(second[2] is > 0f and <= 1f);
        CollectionAssert.AreEqual(copy, first);
        CollectionAssert.AreEqual(new float[] { 1f, -1f, 0f }, input);
        Assert.Throws<ArgumentException>(() => filter.Filter([1f]));
    }
}
