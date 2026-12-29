using System;
using Baballonia.Contracts;
using Baballonia.Services;
using Baballonia.Services.events;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Models;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OpenCvSharp;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class FrameProcessingTests
{
    [TestMethod]
    public void EyePipeline_PreservesWarmupTemporalOrderAndSixOutputs()
    {
        var tensor = new DenseTensor<float>(new[] { 1, 8, 16, 16 });
        var runner = new Mock<IInferenceRunner>();
        runner.Setup(r => r.GetInputTensor()).Returns(tensor);
        runner.Setup(r => r.Run()).Returns(new float[] { .5f, .75f, .25f, .5f, .25f, .75f });

        var source = new Mock<IVideoSource>();
        var frameNumber = 0;
        source.Setup(s => s.GetFrame(ColorType.Gray8)).Returns(() =>
        {
            frameNumber++;
            var frame = new Mat(16, 32, MatType.CV_8UC1, Scalar.All(frameNumber));
            using var right = new Mat(frame, new Rect(16, 0, 16, 16));
            right.SetTo(Scalar.All(100 + frameNumber));
            return frame;
        });
        var transform = new DualImageTransformer();
        transform.LeftTransformer.TargetSize = transform.RightTransformer.TargetSize = new Size(16, 16);
        var bus = new EyePipelineEventBus();
        using var pipeline = new EyeProcessingPipeline(bus)
        {
            VideoSource = source.Object,
            ImageTransformer = transform,
            ImageConverter = new MatToFloatTensorConverter(),
            InferenceService = runner.Object
        };

        for (int i = 0; i < 4; i++)
            Assert.IsNull(pipeline.RunUpdate());

        var previews = 0;
        void Preview(EyePipelineEvents.NewTransformedFrameEvent e)
        {
            previews++;
            Assert.AreEqual(new Vec2b((byte)frameNumber, (byte)(100 + frameNumber)), e.image.At<Vec2b>(0, 0));
        }
        for (int i = 5; i <= 10; i++)
        {
            if (i == 6) bus.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(Preview);
            if (i == 8) bus.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(Preview);
            var result = pipeline.RunUpdate();
            CollectionAssert.AreEqual(new float[] { .25f, 0f, .25f, .25f, 0f, .75f }, result);
            for (int channel = 0; channel < 8; channel++)
            {
                var level = i - channel / 2 + (channel % 2 == 0 ? 100 : 0);
                Assert.AreEqual(level / 255f, tensor[0, channel, 8, 8], 1e-6f);
            }
        }

        Assert.AreEqual(2, previews);
        // When both lids are closed the weighted vertical gaze used to divide by zero.
        runner.Setup(r => r.Run()).Returns(new float[] { .75f, .5f, 1f, .5f, .5f, 1f });
        CollectionAssert.AreEqual(new float[] { 0f, .25f, 0f, 0f, .25f, 0f }, pipeline.RunUpdate());
    }

    [TestMethod]
    public void FacePipeline_ReleasesBorrowedFramesWhenSubscriberThrows()
    {
        using var raw = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(55));
        var source = new Mock<IVideoSource>();
        source.Setup(s => s.GetFrame(ColorType.Gray8)).Returns(raw);
        var bus = new FacePipelineEventBus();
        Mat? borrowed = null;
        bus.Subscribe<FacePipelineEvents.NewTransformedFrameEvent>(e =>
        {
            borrowed = e.image;
            throw new InvalidOperationException();
        });
        using var pipeline = new FaceProcessingPipeline(bus)
        {
            VideoSource = source.Object,
            ImageTransformer = new ImageTransformer()
        };
        Assert.ThrowsExactly<InvalidOperationException>(() => pipeline.RunUpdate());
        Assert.IsTrue(raw.IsDisposed);
        Assert.IsNotNull(borrowed);
        Assert.IsTrue(borrowed.IsDisposed);
    }

    [TestMethod]
    public void Transformer_CropAndBrightnessLeaveSourceAndPreviousResultIntact()
    {
        using var input = new Mat(24, 24, MatType.CV_8UC1, Scalar.All(1));
        using var region = new Mat(input, new Rect(2, 3, 8, 8));
        region.SetTo(Scalar.All(42));
        using var transform = new ImageTransformer
        {
            Transformation = new CameraSettings(Camera.Face, new RegionOfInterest(2, 3, 8, 8), Gamma: 2),
            TargetSize = new Size(12, 12)
        };
        using var result = transform.Apply(input);
        Assert.IsNotNull(result);
        Assert.AreEqual(42d, Cv2.Mean(region).Val0);
        transform.Transformation = transform.Transformation with { Gamma = 3 };
        using var next = transform.Apply(input);
        Assert.IsNotNull(next);
        Assert.AreEqual(126d, Cv2.Mean(next).Val0, 1e-6);
        Assert.AreEqual(84d, Cv2.Mean(result).Val0, 1e-6);
    }

    [TestMethod]
    public void Transformer_ContrastMatchesAcrossApplyAndFusedTensorAndDefaultsFromLegacyJson()
    {
        // Legacy settings JSON without "Contrast" must deserialize with neutral 1.0.
        var legacy = System.Text.Json.JsonSerializer.Deserialize<CameraSettings>(
            """{"Camera":2,"Roi":{"X":0,"Y":0,"Width":16,"Height":16},"RotationRadians":0,"Gamma":1.25,"UseRedChannel":false,"UseHorizontalFlip":false,"UseVerticalFlip":false}""");
        Assert.IsNotNull(legacy);
        Assert.AreEqual(1f, legacy.Contrast, 1e-6f);

        using var input = new Mat(16, 16, MatType.CV_8UC1);
        input.SetTo(Scalar.All(180));
        using var transform = new ImageTransformer
        {
            Transformation = new CameraSettings(Camera.Face, new RegionOfInterest(0, 0, 16, 16), Gamma: 1f, Contrast: 1.5f),
            TargetSize = new Size(16, 16)
        };

        // Expected: (180 - 127.5) * 1.5 + 127.5 = 206.25 -> 206
        using var matResult = transform.Apply(input);
        Assert.IsNotNull(matResult);
        Assert.AreEqual(206d, Cv2.Mean(matResult).Val0, 1e-6);

        var tensor = new DenseTensor<float>([1, 1, 16, 16]);
        Assert.IsTrue(transform.TryApplyToTensor(input, tensor));
        Assert.AreEqual(206f / 255f, tensor[0, 0, 8, 8], 1e-6f);
    }
}
