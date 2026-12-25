using System;
using System.Linq;
using System.Text.Json;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class InferenceBufferTests
{
    [TestMethod]
    public void BundledFaceModelMatchesOscOrderAndHandlesFlatFrames()
    {
        using var session = new InferenceSession("faceModel.onnx");
        var input = session.InputMetadata.Single();
        CollectionAssert.AreEqual(new[] { 1, 1, 240, 240 }, input.Value.Dimensions);
        var metadata = session.ModelMetadata.CustomMetadataMap;
        CollectionAssert.AreEquivalent(new[] { "blendshape_names" }, metadata.Keys.ToArray());
        var names = metadata["blendshape_names"];
        CollectionAssert.AreEqual(ParameterSenderService.FaceExpressionMap.Keys.ToArray(),
            JsonSerializer.Deserialize<string[]>(names));

        var frame = new DenseTensor<float>(input.Value.Dimensions);
        foreach (var level in new[] { 0f, 0.5f, 1f })
        {
            frame.Buffer.Span.Fill(level);
            using var result = session.Run(new[] { NamedOnnxValue.CreateFromTensor(input.Key, frame) });
            var weights = result.Single().AsEnumerable<float>().ToArray();
            Assert.AreEqual(Utils.FaceRawExpressions, weights.Length);
            Assert.IsTrue(weights.All(value => value is >= 0 and <= 1));
            Assert.IsTrue(weights.Skip(38).All(value => value == 0f));
        }
    }

    [TestMethod]
    public void EyePlanesMatchInterleavedConversionAndKeepChannelOrder()
    {
        var converter = new MatToFloatTensorConverter();
        var planes = Enumerable.Range(0, 8).Select(c => new Mat(3, 5, MatType.CV_8UC1, new Scalar(c * 30))).ToArray();
        try
        {
            var planar = new DenseTensor<float>([1, 8, 3, 5]);
            var interleaved = new DenseTensor<float>([1, 8, 3, 5]);
            using var merged = new Mat();
            Cv2.Merge(planes, merged);
            converter.Convert(merged, interleaved);
            converter.ConvertPlanes(planes, planar);
            CollectionAssert.AreEqual(interleaved.Buffer.ToArray(), planar.Buffer.ToArray());
            for (int i = 0; i < planes.Length; i++)
                Assert.AreEqual(i * 30 / 255f, planar[0, i, 2, 4], 1e-6f);
        }
        finally
        {
            foreach (var plane in planes) plane.Dispose();
        }
    }

    [TestMethod]
    public void FaceConversionHandlesStridedFloatInputWithoutRescalingOrMutatingIt()
    {
        using var source = new Mat(3, 8, MatType.CV_32FC1, new Scalar(0.5));
        using var roi = new Mat(source, new Rect(1, 0, 5, 3));
        roi.Set(2, 4, 0.75f);
        var tensor = new DenseTensor<float>([1, 1, 3, 5]);
        var converter = new MatToFloatTensorConverter();
        converter.Convert(roi, tensor);
        Assert.AreEqual(0.5f, tensor[0, 0, 0, 0]);
        Assert.AreEqual(0.75f, tensor[0, 0, 2, 4]);
        converter.Convert(roi, new DenseTensor<float>([1, 1, 6, 10]));
        Assert.AreEqual(5, roi.Cols);
        Assert.AreEqual(3, roi.Rows);
    }

    [TestMethod]
    [DataRow("faceModel.onnx", 45)]
    [DataRow("eyeModel.onnx", 6)]
    public void ReusedBindingsMatchCpuInferenceAndPublishIndependentSnapshots(string model, int count)
    {
        using var runner = new DefaultInferenceRunner(NullLoggerFactory.Instance);
        runner.Setup(model, false, isEyeModel: count == Utils.EyeRawExpressions);
        using var reference = new InferenceSession(model);
        var input = NamedOnnxValue.CreateFromTensor(reference.InputMetadata.Keys.First(), runner.InputTensor);
        runner.InputTensor.Buffer.Span.Fill(0.5f);
        using var expected = reference.Run(new[] { input });
        var values = expected[0].AsEnumerable<float>().ToArray();
        var result = runner.Run();
        Assert.AreEqual(count, result.Length);
        for (var i = 0; i < count; i++)
            Assert.AreEqual(values[i], result[i], 1e-5f);

        var snapshot = result.ToArray();
        runner.InputTensor.Buffer.Span.Clear();
        var next = runner.Run();
        Assert.AreNotSame(result, next);
        CollectionAssert.AreEqual(snapshot, result);
    }
}
