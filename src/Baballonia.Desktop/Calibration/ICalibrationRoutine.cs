using Baballonia.CaptureBin.IO;
using Baballonia.Contracts;
using Baballonia.Services;
using Baballonia.Services.events;
using OpenCvSharp;
using OverlaySDK;
using OverlaySDK.Packets;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

public interface ICalibrationStep
{
    string Name { get; }
    Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);
}

internal static class RoutineWait
{
    // Extra time on top of a routine's nominal length before the overlay is considered unresponsive.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(60);

    public static async Task WaitAsync(Task routineFinished, string name, TimeSpan expected, CancellationToken ct)
    {
        try
        {
            await routineFinished.WaitAsync(expected + Grace, ct);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(string.Format(Assets.Resources.Aero_Calibration_StepTimeout, name));
        }
    }
}

public sealed class BaseTutorialStep(string name, TimeSpan time) : PacketHandlerAdapter, ICalibrationStep
{
    public string Name { get; } = name;
    public TimeSpan TimeToRun { get; } = time;
    private readonly TaskCompletionSource Token = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BaseTutorialStep(string name) : this(name, TimeSpan.FromSeconds(30))
    {
    }

    public async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.RegisterHandler(this);
        try
        {
            dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeToRun));
            await RoutineWait.WaitAsync(Token.Task, Name, TimeToRun, ct);
        }
        finally
        {
            dispatcher.UnRegisterHandler(this);
        }
    }

    public override void OnRoutineFinishedPacket(RoutineFinishedPacket packet)
    {
        Token.TrySetResult();
    }
}

public abstract class PositionalAwareCaptureStep(string name, uint flags, TimeSpan time)
    : PacketHandlerAdapter, ICalibrationStep
{
    public string Name { get; } = name;
    public uint Flags { get; } = flags;

    protected PositionalBinCollector PositionalBinCollector = new(flags);
    protected TaskCompletionSource Token = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The pipeline thread may still be encoding and labeling a frame when
    // the overlay reports completion. Finish it before flushing the capture.
    protected readonly Lock FrameLock = new();
    protected bool ShouldCollect;
    protected TimeSpan TimeToTun = time;

    public abstract Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);

    public override void OnHmdPositionalData(HmdPositionalDataPacket positionalData)
    {
        if (Volatile.Read(ref ShouldCollect))
            PositionalBinCollector.UpdatePositionalData(positionalData);
    }

    public virtual void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        lock (FrameLock)
        {
            if (ShouldCollect && !frame.HasStaleEye) CollectFrame(frame.image);
        }
    }

    protected Frame? CollectFrame(Mat image)
    {
        var images = image.Split();
        try
        {
            return PositionalBinCollector.AddFrame(images[1], images[0]);
        }
        finally
        {
            // The collector retains only the encoded JPEGs.
            foreach (var channel in images) channel.Dispose();
        }
    }

    protected void StartCollecting()
    {
        lock (FrameLock) Volatile.Write(ref ShouldCollect, true);
    }

    protected void StopCollecting()
    {
        lock (FrameLock) Volatile.Write(ref ShouldCollect, false);
    }

    protected Task WaitForRoutineFinishAsync(CancellationToken ct) =>
        RoutineWait.WaitAsync(Token.Task, Name, TimeToTun, ct);

    public override void OnRoutineFinishedPacket(RoutineFinishedPacket packet)
    {
        Token.TrySetResult();
    }

    public void Dispose()
    {
        Token.TrySetCanceled();
    }
}

public abstract class BaseCaptureStep(string name, uint flags, TimeSpan time) : PacketHandlerAdapter, ICalibrationStep
{
    public string Name { get; } = name;
    public uint Flags { get; } = flags;

    protected BinCollector BinCollector = new(flags);
    protected TaskCompletionSource Token = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _frameLock = new();
    private bool _shouldCollect;
    protected TimeSpan TimeToTun = time;

    public abstract Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);

    public virtual void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        lock (_frameLock)
        {
            if (!_shouldCollect || frame.HasStaleEye) return;

            var images = frame.image.Split();
            try
            {
                AddFrame(images);
            }
            finally
            {
                foreach (var channel in images) channel.Dispose();
            }
        }
    }

    public virtual Frame AddFrame(Mat[] images)
    {
        return BinCollector.AddFrame(images[1], images[0]);
    }

    protected void StartCollecting()
    {
        lock (_frameLock) _shouldCollect = true;
    }

    protected void StopCollecting()
    {
        lock (_frameLock) _shouldCollect = false;
    }

    protected Task WaitForRoutineFinishAsync(CancellationToken ct) =>
        RoutineWait.WaitAsync(Token.Task, Name, TimeToTun, ct);

    public override void OnRoutineFinishedPacket(RoutineFinishedPacket packet)
    {
        Token.TrySetResult();
    }

    public void Dispose()
    {
        Token.TrySetCanceled();
    }
}

public class GazeCaptureStep(IEyePipelineEventBus bus, TimeSpan time) : BasePositionalAwareEyeCaptureStep(bus, "gaze",
    CaptureFlags.FLAG_GOOD_DATA |
    CaptureFlags.FLAG_IN_MOVEMENT |
    CaptureFlags.FLAG_VERSION_BIT1 |
    CaptureFlags.FLAG_ROUTINE_BIT1, time)
{
    private static readonly long PosDataTimeoutTicks = (long)(0.2 * Stopwatch.Frequency);
    private long _lastPosDataTicks;

    public GazeCaptureStep(IEyePipelineEventBus bus) : this(bus, TimeSpan.FromSeconds(120))
    {
    }

    public override void OnHmdPositionalData(HmdPositionalDataPacket positionalData)
    {
        if (!Volatile.Read(ref ShouldCollect)) return;
        PositionalBinCollector.UpdatePositionalData(positionalData);
        var now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastPosDataTicks, now == 0 ? 1 : now);
    }

    public override void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        lock (FrameLock)
        {
            if (!ShouldCollect || frame.HasStaleEye) return;
            var lastTicks = Volatile.Read(ref _lastPosDataTicks);
            if (lastTicks == 0 || Stopwatch.GetTimestamp() - lastTicks > PosDataTimeoutTicks)
            {
                PositionalBinCollector.OnCameraFrame();
                return;
            }
            var f = CollectFrame(frame.image);
            if (f is not null)
            {
                f.Header = f.Header with
                {
                    RoutineLeftLid = 1,
                    RoutineRightLid = 1,
                };
            }
        }
    }
}

public class BasePositionalAwareEyeCaptureStep(
    IEyePipelineEventBus eyePipelineEvent,
    string name,
    uint flags,
    TimeSpan time)
    : PositionalAwareCaptureStep(name, flags, time)
{
    public override async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.RegisterHandler(this);

        eyePipelineEvent.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);

        try
        {
            dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeToTun));
            StartCollecting();
            await WaitForRoutineFinishAsync(ct);
        }
        finally
        {
            StopCollecting();
            eyePipelineEvent.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);
            dispatcher.UnRegisterHandler(this);
        }

        PositionalBinCollector.WriteBin(Name + ".bin");
    }
}

public class BaseEyeCaptureStep(
    IEyePipelineEventBus eyePipelineEvent,
    string name,
    uint flags,
    TimeSpan time,
    float lid = 0,
    float browRaise = 0,
    float browAngry = 0,
    float widen = 0,
    float squint = 0,
    float dilate = 0)
    : BaseCaptureStep(name, flags, time)
{
    public override async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.RegisterHandler(this);

        eyePipelineEvent.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);

        try
        {
            dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeToTun));
            StartCollecting();
            await WaitForRoutineFinishAsync(ct);
        }
        finally
        {
            StopCollecting();
            eyePipelineEvent.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);
            dispatcher.UnRegisterHandler(this);
        }

        BinCollector.WriteBin(Name + ".bin");
    }

    public override Frame AddFrame(Mat[] images)
    {
        var frame = base.AddFrame(images);
        frame.Header = frame.Header with
        {
            RoutineLeftLid = lid,
            RoutineRightLid = lid,
            RoutineBrowRaise = browRaise,
            RoutineBrowAngry = browAngry,
            RoutineWiden = widen,
            RoutineSquint = squint,
            RoutineDilate = dilate,
        };
        return frame;
    }
}

public class CommandDispatchStep(string name) : ICalibrationStep
{
    public string Name { get; } = name;

    public Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.Dispatch(new RunFixedLenghtRoutinePacket(Name));
        return Task.CompletedTask;
    }
}

public class TrainerCalibrationStep(ITrainerService overlayTrainer) : ICalibrationStep
{
    private static readonly long MinBatchDispatchIntervalTicks = Stopwatch.Frequency / 20;

    public string Name => "trainer";

    public async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeSpan.FromSeconds(120)));
        long lastBatchDispatchTicks = 0;
        var onProgressHandler = (TrainerProgressReportPacket packet) =>
        {
            if (packet.ProgressName == "Batch")
            {
                var now = Stopwatch.GetTimestamp();
                if (packet.CurrentProgress < packet.TargetProgress &&
                    lastBatchDispatchTicks != 0 &&
                    now - lastBatchDispatchTicks < MinBatchDispatchIntervalTicks)
                {
                    return;
                }
                lastBatchDispatchTicks = now;
            }
            dispatcher.Dispatch(packet);
        };
        overlayTrainer.OnProgress += onProgressHandler;
        try
        {
            overlayTrainer.RunTraining(Path.Combine(Utils.ModelDataDirectory, "user_cal.bin"),
                Path.Combine(Utils.ModelDataDirectory, "tuned_temporal_eye_tracking_latest.onnx"), ct);
            await overlayTrainer.WaitAsync();
        }
        finally
        {
            overlayTrainer.OnProgress -= onProgressHandler;
        }
    }
}

public class EyeCaptureStepFactory(IEyePipelineEventBus eyePipelineEvent)
{
    public BaseEyeCaptureStep Create(string name, uint flags, TimeSpan time,
        float lid = 0,
        float browRaise = 0,
        float browAngry = 0,
        float widen = 0,
        float squint = 0,
        float dilate = 0) =>
        new(eyePipelineEvent, name, flags, time, lid, browRaise, browAngry, widen, squint, dilate);
}

public class MergeBinsStep(params string[] binNames) : ICalibrationStep
{
    public string Name => "bin_merger";

    public Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        MergeBins("user_cal.bin", binNames, ct);
        return Task.CompletedTask;
    }

    internal static void MergeBins(string result, string[] inputs, CancellationToken ct)
    {
        EyeCaptureFile.Save(result, output =>
        {
            foreach (var input in inputs)
            {
                var path = Path.Combine(Utils.ModelDataDirectory, input);
                var isBlink = Path.GetFileName(path) == "blink.bin";
                CaptureBin.IO.CaptureBin.HeaderTransform? transform = isBlink
                    ? static (ref CaptureFrameHeader header) =>
                    {
                        // Older quick and blink-only routines marked closed eyes as
                        // gaze targets. Correct reused samples only in the merged file.
                        header.RoutineState &= ~CaptureFlags.FLAG_ROUTINE_BIT1;
                    }
                    : null;

                var copied = CaptureBin.IO.CaptureBin.CopyCompleteFrames(path, output, transform, ct);
                if (copied == 0)
                    throw new InvalidDataException(Assets.Resources.Home_Face_Capture_Camera_Not_Running);
            }
        });
    }
}

public class EyeCalibration(
    EyeCaptureStepFactory eyeCaptureStepFactory,
    ITrainerService trainer,
    IEyePipelineEventBus eyePipelineEventBus)
{
    private BaseEyeCaptureStep BlinkStep() => eyeCaptureStepFactory.Create("blink",
        CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_IN_MOVEMENT | CaptureFlags.FLAG_VERSION_BIT1,
        TimeSpan.FromSeconds(20), lid: 0);

    public IEnumerable<ICalibrationStep> BasicAllCalibration()
    {
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorial"),
            new GazeCaptureStep(eyePipelineEventBus),
            new BaseTutorialStep("blinktutorial", TimeSpan.FromSeconds(10)),
            BlinkStep(),

            // new BaseTutorialStep("widentutorial", TimeSpan.FromSeconds(10)),
            // eyeCaptureStepFactory.Create("widen",
            //     CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_VERSION_BIT1, TimeSpan.FromSeconds(20), widen: 1, lid: 1),
            // 
            // new BaseTutorialStep("squinttutorial", TimeSpan.FromSeconds(10)),
            // eyeCaptureStepFactory.Create("squint",
            //     CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_VERSION_BIT1, TimeSpan.FromSeconds(20), squint: 1, lid: 1),
            // 
            // new BaseTutorialStep("browtutorial", TimeSpan.FromSeconds(10)),
            // eyeCaptureStepFactory.Create("brow",
            //     CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_VERSION_BIT1, TimeSpan.FromSeconds(20), browAngry: 1, lid: 1),
            // steps.Add(new BaseTutorialStep("covergencetutorial"));
            // steps.Add(_eyeCaptureStepFactory.Create("covergence",
            //     CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_WHATEVER_NOT_IMPLEMENTED));

            // new MergeBinsStep("gaze.bin", "blink.bin", "widen.bin", "squint.bin", "brow.bin"),
            new MergeBinsStep("gaze.bin", "blink.bin"),
            new TrainerCalibrationStep(trainer),
            new CommandDispatchStep("close")

        ];

        return steps;
    }

    public IEnumerable<ICalibrationStep> BasicAllCalibrationQuick()
    {
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", TimeSpan.FromSeconds(5)),
            new GazeCaptureStep(eyePipelineEventBus, TimeSpan.FromSeconds(10)),
            new BaseTutorialStep("blinktutorial", TimeSpan.FromSeconds(4)),
            BlinkStep(),

            //new BaseTutorialStep("widentutorial", TimeSpan.FromSeconds(4)),
            //eyeCaptureStepFactory.Create("widen",
            //    CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_VERSION_BIT1, TimeSpan.FromSeconds(20)),
            //
            //new BaseTutorialStep("squinttutorial", TimeSpan.FromSeconds(4)),
            //eyeCaptureStepFactory.Create("squint",
            //    CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_VERSION_BIT1, TimeSpan.FromSeconds(20)),
            //
            //new BaseTutorialStep("browtutorial", TimeSpan.FromSeconds(4)),
            //eyeCaptureStepFactory.Create("brow",
            //    CaptureFlags.FLAG_GOOD_DATA | CaptureFlags.FLAG_VERSION_BIT1, TimeSpan.FromSeconds(20)),

            //new MergeBinsStep("gaze.bin", "blink.bin", "widen.bin", "squint.bin", "brow.bin"),
            new MergeBinsStep("gaze.bin", "blink.bin"),
            new TrainerCalibrationStep(trainer),
            new CommandDispatchStep("close")

        ];

        return steps;
    }

    public IEnumerable<ICalibrationStep> GazeCalibration()
    {
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", TimeSpan.FromSeconds(5)),
            new GazeCaptureStep(eyePipelineEventBus),

            new MergeBinsStep("gaze.bin", "blink.bin"),
            new TrainerCalibrationStep(trainer),
            new CommandDispatchStep("close")

        ];

        return steps;
    }

    public IEnumerable<ICalibrationStep> BlinkCalibration()
    {
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("blinktutorial", TimeSpan.FromSeconds(4)),
            BlinkStep(),

            new MergeBinsStep("gaze.bin", "blink.bin"),
            new TrainerCalibrationStep(trainer),
            new CommandDispatchStep("close")

        ];

        return steps;
    }
}
