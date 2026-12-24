using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Baballonia.Contracts;
using Capture = Baballonia.SDK.Capture;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Filters;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OpenCvSharp;

namespace Baballonia.Tests.Services;

[TestClass, DoNotParallelize]
public class FrameToOscLatencyTests
{
    private sealed class TestCamera() : Capture("synthetic", NullLogger.Instance)
    {
        public override Task<bool> StartCapture() => Task.FromResult(IsReady = true);
        public override Task<bool> StopCapture()
        {
            IsReady = false;
            return Task.FromResult(true);
        }
        public void Publish(Mat bgr) => SetRawMat(bgr);
    }

    // For comparison with the old UI-timer loop, set BABALLONIA_BENCH_DISPATCHER=1 and run
    // this test alone in its own test process. Avalonia initialization is process-wide.
    [TestMethod, TestCategory("Performance")]
    public Task FaceFrameToLoopbackOsc()
    {
        if (Environment.GetEnvironmentVariable("BABALLONIA_BENCH_DISPATCHER") != "1")
            return MeasureAsync();

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            bool highResolution = OperatingSystem.IsWindows() && Utils.TimeBeginPeriod(1) == 0;
            try
            {
                AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
                using var stop = new CancellationTokenSource();
                var run = Task.Run(async () =>
                {
                    try { await MeasureAsync(); }
                    finally { stop.Cancel(); }
                });
                Dispatcher.UIThread.MainLoop(stop.Token);
                run.GetAwaiter().GetResult();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
            finally { if (highResolution) Utils.TimeEndPeriod(1); }
        }) { IsBackground = true };
        if (OperatingSystem.IsWindows()) ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        return done.Task;
    }

    private static async Task MeasureAsync()
    {
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.ReceiveTimeout = 5000;
        var target = new Mock<IOscTarget>().SetupAllProperties().Object;
        target.DestinationAddress = IPAddress.Loopback.ToString();
        target.OutPort = ((IPEndPoint)receiver.LocalEndPoint!).Port;
        var settings = Mock.Of<ILocalSettingsService>();
        var logger = NullLogger<OscSendService>.Instance;
        var module = new VrcftModuleSendService(logger, target);
        var dfr = new DfrSendService(logger, target);
        var vrchat = new VrchatSendService(logger, target);
        using var moduleLifetime = module as IDisposable;
        using var dfrLifetime = dfr as IDisposable;
        using var vrchatLifetime = vrchat as IDisposable;

        var camera = new TestCamera();
        var input = new SingleCameraSource(NullLogger.Instance, camera, camera.Source);
        Assert.IsTrue(input.Start());
        var runner = new DefaultInferenceRunner(NullLoggerFactory.Instance);
        runner.Setup(Path.Combine(AppContext.BaseDirectory, "faceModel.onnx"),
            useGpu: Environment.GetEnvironmentVariable("BABALLONIA_BENCH_GPU") == "1");
        var faceBus = new FacePipelineEventBus();
        var eyeBus = new EyePipelineEventBus();
        var face = new FaceProcessingPipeline(faceBus)
        {
            VideoSource = input,
            ImageTransformer = new ImageTransformer
            {
                Transformation = new CameraSettings(Camera.Face, new RegionOfInterest(160, 80, 320, 320))
            },
            ImageConverter = new MatToFloatTensorConverter(),
            InferenceService = runner,
            Filter = new OneEuroFilter(new float[Utils.FaceRawExpressions], 0.5f, 3f)
        };
        var eye = new EyeProcessingPipeline(eyeBus);
        using var faceLifetime = face as IDisposable;
        using var eyeLifetime = eye as IDisposable;
        using var loop = new ProcessingLoopService(NullLogger<ProcessingLoopService>.Instance,
            eye, face, faceBus, eyeBus, null!, null!);
        var calibration = new CalibrationService(settings, loop);
        using var calibrationLifetime = calibration as IDisposable;
        using var sender = new ParameterSenderService(module, dfr, vrchat, new UnsupportedNativeVrcftService(),
            settings, calibration, loop, NullLogger<ParameterSenderService>.Instance);
        await sender.StartAsync(CancellationToken.None);
        try
        {
            // One frame in flight keeps UDP packets attributable to their input frame. Time
            // starts at SDK publication, excluding sensor exposure, decoding and frame synthesis.
            const int warmups = 30, samples = 400;
            double[] first = new double[samples], complete = new double[samples];
            var packets = Enumerable.Range(0, Utils.FaceRawExpressions).Select(_ => new byte[256]).ToArray();
            var sizes = new int[packets.Length];
            var pixels = new byte[480 * 640 * 3];
            new Random(42).NextBytes(pixels);
            using var background = Mat.FromPixelData(480, 640, MatType.CV_8UC3, pixels);
            ProcessCost cost = default;
            for (int i = -warmups; i < samples; i++)
            {
                if (i == 0) cost = ProcessCost.Snapshot();
                var frame = background.Clone();
                Cv2.Ellipse(frame, new OpenCvSharp.Point(320, 240), new OpenCvSharp.Size(100, 24 + i % 20),
                    0, 0, 360, new Scalar(35, 35, 90), -1);
                var start = Stopwatch.GetTimestamp();
                camera.Publish(frame);
                sizes[0] = receiver.Receive(packets[0]);
                var received = Stopwatch.GetTimestamp();
                for (int j = 1; j < packets.Length; j++)
                    sizes[j] = receiver.Receive(packets[j]);
                var end = Stopwatch.GetTimestamp();
                if (i >= 0)
                {
                    first[i] = Stopwatch.GetElapsedTime(start, received).TotalMilliseconds;
                    complete[i] = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
                }
                CheckFrame(packets, sizes);
            }
            Console.WriteLine($"SDK to loopback OSC, {runner.ExecutionProvider} face ONNX, 640x480 BGR, {samples} frames after {warmups} warmups");
            cost.Report(samples);
            Report("First channel", first);
            Report("All channels", complete);
        }
        finally
        {
            await sender.StopAsync(CancellationToken.None);
        }
    }

    private static void CheckFrame(byte[][] packets, int[] sizes)
    {
        var expected = new HashSet<string>(ParameterSenderService.FaceExpressionMap.Values);
        for (int j = 0; j < packets.Length; j++)
        {
            var payload = packets[j].AsSpan(0, sizes[j]);
            var address = Encoding.ASCII.GetString(payload[..payload.IndexOf((byte)0)]);
            Assert.IsTrue(expected.Remove(address), $"Duplicate or unexpected OSC address {address}");
            Assert.IsTrue(payload[^8..^4].SequenceEqual(",f\0\0"u8));
            Assert.IsTrue(float.IsFinite(BinaryPrimitives.ReadSingleBigEndian(payload[^4..])));
        }
        Assert.AreEqual(0, expected.Count);
    }

    private static void Report(string label, double[] values)
    {
        Array.Sort(values);
        double Percentile(double p) => values[(int)Math.Ceiling(p * values.Length) - 1];
        Console.WriteLine($"{label} p50 {Percentile(.50):F3} ms, p95 {Percentile(.95):F3} ms, p99 {Percentile(.99):F3} ms");
    }
}
