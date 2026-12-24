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
using System.Linq;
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
    protected bool ShouldCollect = false;
    protected TimeSpan TimeToTun = time;

    public abstract Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);

    public override void OnHmdPositionalData(HmdPositionalDataPacket positionalData)
    {
        if (!ShouldCollect)
            return;
        PositionalBinCollector.UpdatePositionalData(positionalData);
    }

    public virtual void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        if (!ShouldCollect)
            return;

        CollectFrame(frame.image);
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
        ShouldCollect = true;
    }

    protected void StopCollecting()
    {
        ShouldCollect = false;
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
    protected bool ShouldCollect = false;
    protected TimeSpan TimeToTun = time;

    public abstract Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);

    public virtual void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        if (!ShouldCollect)
            return;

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

    public virtual Frame AddFrame(Mat[] images)
    {
        return BinCollector.AddFrame(images[1], images[0]);
    }

    protected void StartCollecting()
    {
        ShouldCollect = true;
    }

    protected void StopCollecting()
    {
        ShouldCollect = false;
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
    private Stopwatch _posDataTimer = new();
    private readonly TimeSpan _posDataTimeout = TimeSpan.FromSeconds(0.2);

    public GazeCaptureStep(IEyePipelineEventBus bus) : this(bus, TimeSpan.FromSeconds(120))
    {
    }

    public override void OnHmdPositionalData(HmdPositionalDataPacket positionalData)
    {
        if (!ShouldCollect)
            return;

        PositionalBinCollector.UpdatePositionalData(positionalData);
        _posDataTimer.Restart();
    }

    public override void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        if (!ShouldCollect)
            return;
        if (_posDataTimer.Elapsed <= _posDataTimeout)
        {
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
    public string Name => "trainer";

    public async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeSpan.FromSeconds(120)));
        var onProgressHandler = (TrainerProgressReportPacket packet) => { dispatcher.Dispatch(packet); };
        overlayTrainer.OnProgress += onProgressHandler;
        try
        {
            overlayTrainer.RunTraining(Path.Combine(Utils.ModelDataDirectory, "user_cal.bin"),
                Path.Combine(Utils.ModelDataDirectory, "tuned_temporal_eye_tracking_latest.onnx"));
            await overlayTrainer.WaitAsync().WaitAsync(ct);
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
        MergeBins("user_cal.bin", binNames);
        return Task.CompletedTask;
    }

    private static void MergeBins(string result, params string[] inputs)
    {
        var resultPath = Path.Combine(Utils.ModelDataDirectory, result);
        var inputPaths = inputs.Select(i => Path.Combine(Utils.ModelDataDirectory, i)).ToArray();
        CaptureBin.IO.CaptureBin.Concatenate(resultPath, inputPaths);
    }
}

public class EyeCalibration(
    EyeCaptureStepFactory eyeCaptureStepFactory,
    ITrainerService trainer,
    IEyePipelineEventBus eyePipelineEventBus)
{
    public IEnumerable<ICalibrationStep> BasicAllCalibration()
    {
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorial"),
            new GazeCaptureStep(eyePipelineEventBus),
            new BaseTutorialStep("blinktutorial", TimeSpan.FromSeconds(10)),
            eyeCaptureStepFactory.Create("blink",
                CaptureFlags.FLAG_GOOD_DATA |
                CaptureFlags.FLAG_IN_MOVEMENT |
                CaptureFlags.FLAG_VERSION_BIT1,
                TimeSpan.FromSeconds(20), lid: 0
            ),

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
            eyeCaptureStepFactory.Create("blink",
                CaptureFlags.FLAG_GOOD_DATA |
                CaptureFlags.FLAG_IN_MOVEMENT |
                CaptureFlags.FLAG_VERSION_BIT1 |
                CaptureFlags.FLAG_ROUTINE_BIT1,
                TimeSpan.FromSeconds(20)
            ),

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
            eyeCaptureStepFactory.Create("blink",
                CaptureFlags.FLAG_GOOD_DATA |
                CaptureFlags.FLAG_IN_MOVEMENT |
                CaptureFlags.FLAG_VERSION_BIT1 |
                CaptureFlags.FLAG_ROUTINE_BIT1,
                TimeSpan.FromSeconds(20)
            ),

            new MergeBinsStep("gaze.bin", "blink.bin"),
            new TrainerCalibrationStep(trainer),
            new CommandDispatchStep("close")

        ];

        return steps;
    }
}
