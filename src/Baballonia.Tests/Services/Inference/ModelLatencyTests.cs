using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Baballonia.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Services.Inference;

[TestClass, DoNotParallelize]
public class ModelLatencyTests
{
    [TestMethod, TestCategory("Performance")]
    [DataRow("faceModel.onnx", false, Utils.FaceRawExpressions)]
    [DataRow("eyeModel.onnx", true, Utils.EyeRawExpressions)]
    public void MeasureInferenceOnly(string file, bool eye, int channels)
    {
        using var runner = new DefaultInferenceRunner(NullLoggerFactory.Instance);
        var useGpu = Environment.GetEnvironmentVariable("BABALLONIA_BENCH_GPU") == "1";
        var setup = Stopwatch.StartNew();
        runner.Setup(Path.Combine(AppContext.BaseDirectory, file), useGpu, isEyeModel: eye);
        setup.Stop();

        // Include runtime transfers and reading the result, exclude image processing,
        // synthetic input generation, filtering, OSC delivery and assertions.
        const int warmups = 30, samples = 600;
        double[] times = new double[samples];
        var random = new Random(934);
        var frames = Enumerable.Range(0, 8).Select(_ =>
            Enumerable.Range(0, runner.InputTensor.Buffer.Length).Select(_ => random.NextSingle()).ToArray()).ToArray();
        float[][] reference = new float[frames.Length][];
        ProcessCost cost = default;
        for (var i = 0; i < warmups + samples; i++)
        {
            if (i == warmups) cost = ProcessCost.Snapshot();
            var index = i % frames.Length;
            frames[index].CopyTo(runner.InputTensor.Buffer.Span);
            var start = Stopwatch.GetTimestamp();
            var result = runner.Run();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (i >= warmups) times[i - warmups] = elapsed;

            Assert.AreEqual(channels, result.Length);
            reference[index] ??= result;
            for (var j = 0; j < channels; j++)
            {
                Assert.IsTrue(float.IsFinite(result[j]));
                Assert.AreEqual(reference[index][j], result[j], 1e-5f);
            }
        }
        cost.Report(samples);
        Assert.IsTrue(reference.Skip(1).Any(values => !values.SequenceEqual(reference[0])),
            "The model returned the same output for every input.");
        Array.Sort(times);
        Console.WriteLine($"{file} {runner.ExecutionProvider} setup including warm-up {setup.Elapsed.TotalMilliseconds:F1} ms");
        Console.WriteLine($"Run only ({samples} samples) p50 {times[samples / 2 - 1]:F3} ms, p95 {times[samples * 95 / 100 - 1]:F3} ms, p99 {times[samples * 99 / 100 - 1]:F3} ms");
    }
}
