using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.CaptureBin.IO;
using Baballonia.Contracts;
using Baballonia.Desktop.Calibration;
using Baballonia.Services;
using Baballonia.Services.events;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OpenCvSharp;
using OverlaySDK.Packets;
using Bin = Baballonia.CaptureBin.IO.CaptureBin;

namespace Baballonia.Tests.Calibration;

[TestClass]
public class EyeCaptureDataTests
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private string Gaze => Path.Combine(_directory.FullName, "gaze.bin");
    private string Blink => Path.Combine(_directory.FullName, "blink.bin");
    private string Merged => Path.Combine(_directory.FullName, "user_cal.bin");

    [TestCleanup]
    public void Cleanup() => _directory.Delete(recursive: true);

    [TestMethod]
    public void OnlyGazeStepsLabelSamplesAsGazeTargets()
    {
        var bus = new EyePipelineEventBus();
        var routines = new EyeCalibration(new EyeCaptureStepFactory(bus), Mock.Of<ITrainerService>(), bus);
        const uint common = CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_IN_MOVEMENT | CaptureFlags.FLAG_VERSION_BIT1;
        foreach (var steps in new[] { routines.BasicAllCalibration(), routines.BasicAllCalibrationQuick(), routines.BlinkCalibration() })
            Assert.AreEqual(common, steps.OfType<BaseEyeCaptureStep>().Single().Flags);
        foreach (var steps in new[] { routines.BasicAllCalibration(), routines.BasicAllCalibrationQuick(), routines.GazeCalibration() })
            Assert.AreEqual(common | CaptureFlags.FLAG_ROUTINE_BIT1, steps.OfType<GazeCaptureStep>().Single().Flags);
    }

    private sealed class TestGaze() : GazeCaptureStep(new EyePipelineEventBus())
    {
        public void Start() => StartCollecting();
        public void Finish(string path)
        {
            StopCollecting();
            PositionalBinCollector.WriteBin(path);
        }
    }

    [TestMethod]
    public async Task StationaryHeadsetCanPauseGazeLabelsWhileTheCameraKeepsRunning()
    {
        var gaze = new TestGaze();
        using var image = new Mat(24, 32, MatType.CV_8UC2, new Scalar(24, 192));
        gaze.Start();
        gaze.OnHmdPositionalData(new HmdPositionalDataPacket());
        gaze.OnNewEyeFrame(new(image));
        await Task.Delay(EyeCaptureFile.CameraTimeout + TimeSpan.FromMilliseconds(100));
        gaze.OnNewEyeFrame(new(image));
        gaze.Finish(Gaze);
        Assert.AreEqual(1, Bin.ReadAll(Gaze).Count);
    }

    [TestMethod]
    public void GazeCapturePairsTheCorrectImagesWithLivePositionAndOpenLids()
    {
        var gaze = new TestGaze();
        using var image = new Mat(24, 32, MatType.CV_8UC2, new Scalar(24, 192));
        gaze.Start();
        gaze.OnNewEyeFrame(new(image)); // No matching position yet.
        gaze.OnHmdPositionalData(new HmdPositionalDataPacket
        {
            LeftEyePitch = 5, RightEyePitch = -9, LeftEyeYaw = 14, RightEyeYaw = -8
        });
        gaze.OnNewEyeFrame(new(image));
        gaze.Finish(Gaze);

        var frame = Bin.ReadAll(Gaze).Single();
        Assert.AreEqual(1f, frame.Header.RoutineLeftLid);
        Assert.AreEqual(1f, frame.Header.RoutineRightLid);
        Assert.AreEqual(5f, frame.Header.LeftEyePitch);
        Assert.AreEqual(-9f, frame.Header.RightEyePitch);
        Assert.AreEqual(-14f, frame.Header.LeftEyeYaw);
        Assert.AreEqual(8f, frame.Header.RightEyeYaw);
        using var left = frame.DecodeLeftGray();
        using var right = frame.DecodeRightGray();
        Assert.AreEqual(192d, Cv2.Mean(left).Val0, 1d);
        Assert.AreEqual(24d, Cv2.Mean(right).Val0, 1d);
    }

    private sealed class DelayedLabel() : BaseEyeCaptureStep(new EyePipelineEventBus(), "blink", 0, TimeSpan.Zero)
    {
        public readonly TaskCompletionSource Encoding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Start() => StartCollecting();
        public void Finish(string path)
        {
            StopCollecting();
            BinCollector.WriteBin(path);
        }

        public override Frame AddFrame(Mat[] images)
        {
            var frame = base.AddFrame(images);
            Encoding.SetResult();
            Release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            frame.Header.RoutineSquint = 1;
            return frame;
        }
    }

    [TestMethod]
    public async Task FinishingCaptureWaitsForInFlightLabels()
    {
        var blink = new DelayedLabel();
        using var image = new Mat(24, 32, MatType.CV_8UC2, new Scalar(24, 192));
        blink.Start();
        var encoding = Task.Run(() => blink.OnNewEyeFrame(new EyePipelineEvents.NewTransformedFrameEvent(image)));
        await blink.Encoding.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var finishing = Task.Run(() => blink.Finish(Blink));
        try
        {
            await Task.Delay(100);
            Assert.IsFalse(finishing.IsCompleted);
        }
        finally
        {
            blink.Release.SetResult();
            await Task.WhenAll(encoding, finishing);
        }
        Assert.AreEqual(1f, Bin.ReadAll(Blink).Single().Header.RoutineSquint);
    }

    [TestMethod]
    public void CameraLossDuringBlinkPreservesPreviousRecording()
    {
        byte[] previous = [1, 2, 3];
        File.WriteAllBytes(Blink, previous);
        using var image = new Mat(24, 32, MatType.CV_8UC1, Scalar.All(88));
        var samples = new BinCollector(CaptureFlags.FLAG_GOOD_DATA);
        var lastFrame = samples.AddFrame(image, image);
        lastFrame.Header.Timestamp = (ulong)DateTimeOffset.UtcNow.AddSeconds(-10).ToUnixTimeMilliseconds();
        Assert.ThrowsExactly<InvalidDataException>(() => samples.WriteBin(Blink));
        CollectionAssert.AreEqual(previous, File.ReadAllBytes(Blink));
    }

    [TestMethod]
    public void EmptyCapturesKeepThePreviousSamples()
    {
        byte[] previous = [1, 2, 3];
        File.WriteAllBytes(Gaze, previous);
        File.WriteAllBytes(Blink, previous);
        Assert.ThrowsExactly<InvalidDataException>(() => new PositionalBinCollector(0).WriteBin(Gaze));
        Assert.ThrowsExactly<InvalidDataException>(() => new BinCollector(0).WriteBin(Blink));
        CollectionAssert.AreEqual(previous, File.ReadAllBytes(Gaze));
        CollectionAssert.AreEqual(previous, File.ReadAllBytes(Blink));
    }

    [TestMethod]
    public void MergeRepairsOldBlinkFlagsWithoutModifyingSourceCaptures()
    {
        const uint flags = CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_ROUTINE_BIT1;
        using var image = new Mat(24, 32, MatType.CV_8UC1, Scalar.All(88));
        var frames = new BinCollector(flags);
        frames.AddFrame(image, image);
        frames.WriteBin(Gaze);
        frames.AddFrame(image, image);
        frames.WriteBin(Blink);
        var original = File.ReadAllBytes(Blink);

        MergeBinsStep.MergeBins(Merged, [Gaze, Blink], CancellationToken.None);
        var merged = Bin.ReadAll(Merged);
        Assert.AreEqual(2, merged.Count);
        Assert.AreEqual(flags, merged[0].Header.RoutineState);
        Assert.AreEqual(CaptureFlags.FLAG_GOOD_DATA, merged[1].Header.RoutineState);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Blink));
        CollectionAssert.AreEqual(Bin.ReadAll(Blink).Single().LeftJpeg, merged[1].LeftJpeg);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(50)]
    [DataRow(101)]
    public void MissingSamplesAndTruncatedRecordsCannotReplaceTrainingData(int size)
    {
        byte[] previous = [1, 2, 3];
        File.WriteAllBytes(Merged, previous);
        var frame = new Frame { LeftJpeg = [1], RightJpeg = [2] };
        Bin.WriteAll(Gaze, [frame]);
        Bin.WriteAll(Blink, [frame]);
        using (var stream = File.OpenWrite(Blink)) stream.SetLength(size);
        Assert.ThrowsExactly<InvalidDataException>(() => MergeBinsStep.MergeBins(Merged, [Gaze, Blink], CancellationToken.None));
        CollectionAssert.AreEqual(previous, File.ReadAllBytes(Merged));
        Assert.AreEqual(3, _directory.GetFiles().Length);
    }
}
