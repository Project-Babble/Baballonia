using System.IO;
using System.Linq;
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
