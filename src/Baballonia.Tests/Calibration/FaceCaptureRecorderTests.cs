using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Baballonia.CaptureBin.IO;
using Baballonia.Desktop.Calibration.FaceCapture;
using Baballonia.Services;
using Baballonia.Services.events;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Calibration;

[TestClass]
public class FaceCaptureRecorderTests
{
    [TestMethod]
    public async Task EyePreflightRequiresARecordableTransformedPair()
    {
        var eyes = new EyePipelineEventBus();
        var ready = FaceCaptureRecorder.WaitForFrameAsync(FaceCaptureSource.EyeCameras,
            new FacePipelineEventBus(), eyes, TimeSpan.FromSeconds(5));
        using var raw = new Mat(16, 32, MatType.CV_8UC1, Scalar.All(20));
        using var pair = new Mat(16, 16, MatType.CV_8UC2, new Scalar(20, 40));
        eyes.Publish(new EyePipelineEvents.NewFrameEvent(raw));
        eyes.Publish(new EyePipelineEvents.NewTransformedFrameEvent(raw));
        eyes.Publish(new EyePipelineEvents.NewTransformedFrameEvent(pair) { HasStaleEye = true });
        Assert.IsFalse(ready.IsCompleted);
        eyes.Publish(new EyePipelineEvents.NewTransformedFrameEvent(pair));
        Assert.IsTrue(await ready);
        Assert.IsFalse(eyes.HasSubscribers<EyePipelineEvents.NewTransformedFrameEvent>());
    }

    [TestMethod]
    [DataRow(false, "face_jaw_open_lips_closed_prep", "jaw_open_lips_closed")]
    [DataRow(true, "face_eye_closed_alt_prep", "eye_closed_alt")]
    [DataRow(false, "face_freeform_mouth_2", "face_freeform_mouth_2")]
    public async Task CameraLossAfterFirstPoseStopsAndReleasesTheCapture(bool eye, string disconnect, string failedStep)
    {
        var path = Path.GetTempFileName();
        try
        {
            var faces = new FacePipelineEventBus();
            var eyes = new EyePipelineEventBus();
            var routine = eye ? FaceCaptureRoutines.EyeBrow : FaceCaptureRoutines.Mouth;
            routine = routine with { Steps = routine.Steps.Take(2).ToArray() };
            var recorder = new FaceCaptureRecorder(routine.Source, path, faces, eyes);
            var session = new FaceCaptureSession(routine, recorder, "interrupted");
            using var image = new Mat(16, 16, eye ? MatType.CV_8UC2 : MatType.CV_8UC1, Scalar.All(60));
            var connected = true;
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => session.RunSequenceAsync((name, _) =>
            {
                if (name == disconnect) connected = false;
                if (!connected) return Task.CompletedTask;
                if (eye)
                    eyes.Publish(new EyePipelineEvents.NewTransformedFrameEvent(image));
                else
                {
                    faces.Publish(new FacePipelineEvents.NewFrameEvent(image));
                    faces.Publish(new FacePipelineEvents.NewTransformedFrameEvent(image));
                }
                return Task.CompletedTask;
            }));

            StringAssert.Contains(error.Message, failedStep);
            Assert.IsFalse(faces.HasSubscribers<FacePipelineEvents.NewFrameEvent>());
            Assert.IsFalse(faces.HasSubscribers<FacePipelineEvents.NewTransformedFrameEvent>());
            Assert.IsFalse(eyes.HasSubscribers<EyePipelineEvents.NewTransformedFrameEvent>());
            Assert.IsTrue(recorder.FrameCount > 0);
            Assert.AreEqual(recorder.FrameCount, CaptureBin.IO.CaptureBin.ReadAll(path).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task GuidedEyeManifestMatchesRecordedPhasesAcrossADroppedWarmup()
    {
        var path = Path.GetTempFileName();
        var manifest = path + ".json";
        try
        {
            var eyes = new EyePipelineEventBus();
            var routine = FaceCaptureRoutines.EyeBrow with
            {
                Steps = FaceCaptureRoutines.EyeBrow.Steps.Take(2).ToArray(),
                AlternateSeconds = 2,
                FreeformPrompts = 1
            };
            var recorder = new FaceCaptureRecorder(routine.Source, path, new FacePipelineEventBus(), eyes);
            var session = new FaceCaptureSession(routine, recorder, "completed");
            using var pair = new Mat(16, 16, MatType.CV_8UC2, new Scalar(20, 40));
            var skipWarmup = true;
            await session.RunSequenceAsync((name, _) =>
            {
                if (name == "face_eye_closed_alt_on" && skipWarmup)
                    skipWarmup = false;
                else
                    eyes.Publish(new EyePipelineEvents.NewTransformedFrameEvent(pair));
                return Task.CompletedTask;
            });
            session.WriteManifest(manifest);

            var frames = CaptureBin.IO.CaptureBin.ReadAll(path);
            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            var segments = json.RootElement.GetProperty("segments");
            Assert.AreEqual(7, segments.GetArrayLength());
            Assert.AreEqual("Warmup", segments[2].GetProperty("phase").GetString());
            Assert.AreEqual(0, segments[2].GetProperty("frame_count").GetInt32());
            Assert.AreEqual(6, frames.Count);
            var next = 0;
            foreach (var segment in segments.EnumerateArray())
            {
                Assert.AreEqual(next, segment.GetProperty("first_frame").GetInt32());
                var count = segment.GetProperty("frame_count").GetInt32();
                if (count == 0) continue;
                Assert.AreEqual(1, count);
                var flags = frames[next++].Header.RoutineState;
                var phase = (FaceCapturePhase)((flags & FaceCaptureFlags.PhaseMask) >> FaceCaptureFlags.PhaseShift);
                Assert.AreEqual(segment.GetProperty("phase").GetString(), phase.ToString());
                Assert.AreEqual(segment.GetProperty("step").GetUInt32(), flags & FaceCaptureFlags.StepMask);
            }
            Assert.AreEqual(frames.Count, next);
        }
        finally
        {
            File.Delete(path);
            File.Delete(manifest);
        }
    }

    [TestMethod]
    public async Task FacePairsStayWithinTheirLabelAndSurviveSourceDisposal()
    {
        var path = Path.GetTempFileName();
        try
        {
            var bus = new FacePipelineEventBus();
            await using var recorder = new FaceCaptureRecorder(FaceCaptureSource.FaceCamera, path,
                bus, new EyePipelineEventBus());
            recorder.Start();
            var hold = new FaceCaptureLabel(1, FaceCapturePhase.Hold, null, false);
            var relax = hold with { Phase = FaceCapturePhase.Relax };
            recorder.SetLabel(hold);
            using (var raw = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(20)))
            using (var transformed = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(180)))
            {
                bus.Publish(new FacePipelineEvents.NewFrameEvent(raw));
                Assert.AreEqual(0, recorder.SetLabel(relax));
                bus.Publish(new FacePipelineEvents.NewTransformedFrameEvent(transformed));
                Assert.AreEqual(0, recorder.FrameCount);

                bus.Publish(new FacePipelineEvents.NewFrameEvent(raw));
                bus.Publish(new FacePipelineEvents.NewTransformedFrameEvent(transformed));
                Assert.AreEqual(1, recorder.SetLabel(null));
                bus.Publish(new FacePipelineEvents.NewFrameEvent(raw));
                bus.Publish(new FacePipelineEvents.NewTransformedFrameEvent(transformed));
            }

            await recorder.StopAsync();
            var frame = CaptureBin.IO.CaptureBin.ReadAll(path).Single();
            Assert.AreEqual(FaceCaptureFlags.Compose(relax, false), frame.Header.RoutineState);
            using var left = frame.DecodeLeftGray();
            using var right = frame.DecodeRightGray();
            Assert.AreEqual(32, left.Width);
            Assert.AreEqual(16, right.Width);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task NeutralFramesHaveOpenLidsAndPreserveChannelOrder()
    {
        var path = Path.GetTempFileName();
        try
        {
            var bus = new EyePipelineEventBus();
            await using var recorder = new FaceCaptureRecorder(FaceCaptureSource.EyeCameras, path,
                new FacePipelineEventBus(), bus);
            recorder.Start();
            var neutral = new FaceCaptureLabel(2, FaceCapturePhase.AlternateOff, EyeHeaderLabels.Neutral, false);
            recorder.SetLabel(neutral);
            using (var eyes = new Mat(16, 16, MatType.CV_8UC2, new Scalar(40, 220)))
                bus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(eyes));
            await recorder.StopAsync();

            var frame = CaptureBin.IO.CaptureBin.ReadAll(path).Single();
            Assert.AreEqual(1f, frame.Header.RoutineLeftLid);
            Assert.AreEqual(1f, frame.Header.RoutineRightLid);
            Assert.AreEqual(FaceCaptureFlags.Compose(neutral, true), frame.Header.RoutineState);
            using var left = frame.DecodeLeftGray();
            using var right = frame.DecodeRightGray();
            Assert.AreEqual(220d, Cv2.Mean(left).Val0, 1d);
            Assert.AreEqual(40d, Cv2.Mean(right).Val0, 1d);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
