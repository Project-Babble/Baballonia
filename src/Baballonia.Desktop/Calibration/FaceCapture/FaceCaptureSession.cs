using OverlaySDK;
using OverlaySDK.Packets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration.FaceCapture;

/// <summary>Thrown when the overlay disconnects before the capture finished.</summary>
public sealed class OverlayTerminatedException() : Exception("The overlay closed before the face capture finished");

/// <summary>Thrown when the overlay never finishes a routine, e.g. because its version doesn't know the name.</summary>
public sealed class OverlayUnresponsiveException(string routineName)
    : Exception($"The overlay did not finish routine '{routineName}' in time; it may be too old to support it");

/// <summary>
/// Runs one guided face capture (a port of Babble-Guided-Dataset-Capture's sequence) against the VR overlay.
/// Baballonia owns the sequence and labels; the overlay only presents each phase, which it receives
/// as a <see cref="RunVariableLenghtRoutinePacket"/> and acknowledges with a <see cref="RoutineFinishedPacket"/>.
///
/// The overlay only runs routines it has predefined, ignores unknown names and takes no user input, so
/// everything is timed and these names must match Scripts/FaceCaptureRoutines.cs in BabbleCalibration:
///   facetutorial_{routine}           video; ends with the video, not after the requested time
///   per step:
///     face_{step}_prep               image of the next pose, "get ready"
///     hold steps:
///       face_{step}                  image of the pose to hold
///       face_relax                   image of a neutral face
///     alternate steps, repeating:
///       face_{step}_on               image of the pose
///       face_alt_off                 image of a neutral face
///   face_freeform_{routine}_prep     text, freeform intro
///   face_freeform_{routine}_{n}      text, one freeform prompt, n from 1
///   close                            (fixed-length) close the overlay
/// where {routine} is "mouth" or "eye" and {step} is a step's log id, e.g. face_jaw_open.
/// </summary>
public sealed class FaceCaptureSession(
    FaceCaptureRoutineDefinition routine,
    FaceCaptureRecorder recorder,
    string sessionId)
{
    private static readonly TimeSpan TutorialDuration = TimeSpan.FromSeconds(20); // length of the tutorial videos
    private static readonly TimeSpan OverlayGracePeriod = TimeSpan.FromSeconds(10);

    private readonly object _segmentLock = new();
    private readonly List<FaceCaptureSegmentRecord> _segments = new();
    private FaceCaptureSegmentRecord? _openSegment;
    private DateTimeOffset _started;

    public async Task RunAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        await RunSequenceAsync((name, duration) => RunOverlayRoutineAsync(dispatcher, name, duration, ct));
        dispatcher.Dispatch(new RunFixedLenghtRoutinePacket("close"));
    }

    internal async Task RunSequenceAsync(Func<string, TimeSpan, Task> present)
    {
        _started = DateTimeOffset.UtcNow;

        await present($"facetutorial_{routine.Name}", TutorialDuration);

        recorder.Start();
        try
        {
            for (var i = 0; i < routine.Steps.Count; i++)
            {
                var step = routine.Steps[i];
                var stepNumber = i + 1;

                await present($"face_{step.Log}_prep", TimeSpan.FromSeconds(routine.PrepSeconds));

                var firstFrame = recorder.FrameCount;
                if (step.Mode == FaceCaptureStepMode.Alternate)
                {
                    await RunAlternateAsync(present, step, stepNumber);
                }
                else
                {
                    BeginSegment(step.Log, new FaceCaptureLabel(stepNumber, FaceCapturePhase.Hold, step.EyeLabels, step.InMovement));
                    await present($"face_{step.Log}", TimeSpan.FromSeconds(routine.HoldSeconds));

                    BeginSegment("Neutral", new FaceCaptureLabel(stepNumber, FaceCapturePhase.Relax, NeutralEyeLabels, false));
                    await present("face_relax", TimeSpan.FromSeconds(FaceCaptureRoutines.RelaxSeconds));
                    EndSegment();
                }
                RequireFramesSince(firstFrame, step.Log);
            }

            await present($"face_freeform_{routine.Name}_prep", TimeSpan.FromSeconds(routine.PrepSeconds));

            BeginSegment("Freeform", new FaceCaptureLabel(0, FaceCapturePhase.Freeform, null, false));
            for (var prompt = 1; prompt <= routine.FreeformPrompts; prompt++)
            {
                var firstFrame = recorder.FrameCount;
                var name = $"face_freeform_{routine.Name}_{prompt}";
                await present(name, TimeSpan.FromSeconds(FaceCaptureRoutines.FreeformPromptSeconds));
                RequireFramesSince(firstFrame, name);
            }
            EndSegment();
        }
        finally
        {
            EndSegment();
            await recorder.StopAsync();
        }
    }

    // A disconnected camera can leave the overlay running for minutes. Earlier frames
    // would otherwise make an empty remainder look like a successful capture.
    private void RequireFramesSince(int firstFrame, string step)
    {
        if (recorder.FrameCount == firstFrame)
            throw new InvalidDataException($"No frames recorded during guided capture step '{step}'.");
    }

    // Eye/brow neutral is eyes open with relaxed brows; mouth captures carry no eye labels
    private EyeHeaderLabels? NeutralEyeLabels =>
        routine.Source == FaceCaptureSource.EyeCameras ? EyeHeaderLabels.Neutral : null;

    /// <summary>
    /// Alternate steps switch between pose and neutral every half period. The overlay can't change its picture
    /// within a routine, so each half is a routine of its own, which also keeps labels and picture in step.
    /// One extra cycle runs up front: the user is still reading and transitioning during the first pose half,
    /// so it is labelled as warmup (matches the Python tool).
    /// </summary>
    private async Task RunAlternateAsync(Func<string, TimeSpan, Task> present, FaceCaptureStep step, int stepNumber)
    {
        const double period = FaceCaptureRoutines.AlternatePeriodSeconds;
        var half = TimeSpan.FromSeconds(period / 2);
        var cycles = (int)Math.Round(routine.AlternateSeconds / period) + 1;

        for (var cycle = 0; cycle < cycles; cycle++)
        {
            var warmup = cycle == 0;
            BeginSegment(warmup ? $"{step.Log}_warmup" : step.Log, new FaceCaptureLabel(stepNumber,
                warmup ? FaceCapturePhase.Warmup : FaceCapturePhase.AlternateOn, step.EyeLabels, step.InMovement));
            await present($"face_{step.Log}_on", half);

            BeginSegment("Neutral_alt",
                new FaceCaptureLabel(stepNumber, FaceCapturePhase.AlternateOff, NeutralEyeLabels, false));
            await present("face_alt_off", half);
        }

        EndSegment();
    }

    private void BeginSegment(string name, FaceCaptureLabel label)
    {
        lock (_segmentLock)
        {
            var firstFrame = recorder.SetLabel(label);
            CloseOpenSegment(firstFrame);
            _openSegment = new FaceCaptureSegmentRecord
            {
                Name = name,
                Step = label.StepNumber,
                Phase = label.Phase.ToString(),
                StartMs = NowMs(),
                FirstFrame = firstFrame
            };
        }
    }

    private void EndSegment()
    {
        lock (_segmentLock)
        {
            CloseOpenSegment(recorder.SetLabel(null));
        }
    }

    private void CloseOpenSegment(int endFrame)
    {
        if (_openSegment == null) return;
        _openSegment.EndMs = NowMs();
        _openSegment.FrameCount = endFrame - _openSegment.FirstFrame;
        _segments.Add(_openSegment);
        _openSegment = null;
    }

    private static async Task RunOverlayRoutineAsync(OverlayMessageDispatcher dispatcher, string name,
        TimeSpan duration, CancellationToken ct)
    {
        var handler = new RoutineFinishedHandler(name);
        dispatcher.RegisterHandler(handler);
        try
        {
            dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(name, duration));
            await handler.Finished.WaitAsync(duration + OverlayGracePeriod, ct);
        }
        catch (TimeoutException)
        {
            throw new OverlayUnresponsiveException(name);
        }
        finally
        {
            dispatcher.UnRegisterHandler(handler);
        }
    }

    private sealed class RoutineFinishedHandler(string routineName) : PacketHandlerAdapter
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Finished => _finished.Task;

        public override void OnRoutineFinishedPacket(RoutineFinishedPacket packet)
        {
            if (packet.RoutineName == routineName)
                _finished.TrySetResult();
        }

        public override void OnTermination() => _finished.TrySetException(new OverlayTerminatedException());
    }

    public void WriteManifest(string manifestPath)
    {
        var manifest = new FaceCaptureManifest
        {
            SessionId = sessionId,
            Routine = routine.Name,
            Source = routine.Source == FaceCaptureSource.FaceCamera ? "face_camera" : "eye_cameras",
            FrameLayout = routine.Source == FaceCaptureSource.FaceCamera
                ? new FrameLayoutRecord { Left = "face_raw", Right = "face_transformed" }
                : new FrameLayoutRecord { Left = "left_eye", Right = "right_eye" },
            AppVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown",
            StartedUtc = _started,
            FinishedUtc = DateTimeOffset.UtcNow,
            BinFile = Path.GetFileName(recorder.BinPath),
            FrameCount = recorder.FrameCount,
            Timing = new TimingRecord
            {
                PrepSeconds = routine.PrepSeconds,
                HoldSeconds = routine.HoldSeconds,
                RelaxSeconds = FaceCaptureRoutines.RelaxSeconds,
                AlternateSeconds = routine.AlternateSeconds,
                AlternatePeriodSeconds = FaceCaptureRoutines.AlternatePeriodSeconds,
                FreeformSeconds = routine.FreeformPrompts * FaceCaptureRoutines.FreeformPromptSeconds
            },
            Steps = routine.Steps.Select((s, i) => new StepRecord
            {
                Number = i + 1,
                Log = s.Log,
                Display = s.Display,
                Mode = s.Mode.ToString(),
                InMovement = s.InMovement,
                Pose = s.Pose
            }).ToList(),
            Segments = _segments
        };

        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ManifestJsonOptions));
    }

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static long NowMs() => DateTimeOffset.Now.ToUnixTimeMilliseconds();

    // Uploaded next to the .bin so ingestion can map step numbers and phases back to poses.
    private sealed class FaceCaptureManifest
    {
        public string Format { get; init; } = "baballonia_guided_face_capture";
        public int FormatVersion { get; init; } = 1;
        public required string SessionId { get; init; }
        public required string Routine { get; init; }
        public required string Source { get; init; }
        public required FrameLayoutRecord FrameLayout { get; init; }
        public required string AppVersion { get; init; }
        public DateTimeOffset StartedUtc { get; init; }
        public DateTimeOffset FinishedUtc { get; init; }
        public required string BinFile { get; init; }
        public int FrameCount { get; init; }

        public Dictionary<string, string> RoutineStateLayout { get; init; } = new()
        {
            ["bits_0_7"] = "1-based step number (0 = freeform)",
            ["bits_8_11"] = "phase: 1 Hold, 2 Relax, 3 AlternateOn, 4 AlternateOff, 5 Warmup, 6 Freeform",
            ["bit_12"] = "set for the eye/brow routine",
            ["bit_21"] = "FLAG_VERSION_BIT2: guided face capture data",
            ["bit_25"] = "FLAG_IN_MOVEMENT: user shifting the headset during the hold",
            ["bit_26"] = "FLAG_RESTING: neutral face (Relax / AlternateOff)",
            ["bit_30"] = "FLAG_GOOD_DATA: clear for warmup frames"
        };

        public string Timestamps { get; init; } = "unix milliseconds, local clock, same as frame header timestamps";
        public required TimingRecord Timing { get; init; }
        public required List<StepRecord> Steps { get; init; }
        public required List<FaceCaptureSegmentRecord> Segments { get; init; }
    }

    private sealed class FrameLayoutRecord
    {
        public required string Left { get; init; }
        public required string Right { get; init; }
    }

    private sealed class TimingRecord
    {
        public double PrepSeconds { get; init; }
        public double HoldSeconds { get; init; }
        public double RelaxSeconds { get; init; }
        public double AlternateSeconds { get; init; }
        public double AlternatePeriodSeconds { get; init; }
        public double FreeformSeconds { get; init; }
    }

    private sealed class StepRecord
    {
        public int Number { get; init; }
        public required string Log { get; init; }
        public required string Display { get; init; }
        public required string Mode { get; init; }
        public bool InMovement { get; init; }
        public required IReadOnlyDictionary<string, float> Pose { get; init; }
    }
}

/// <summary>One labelled span, named like the Python tool's _expressions.bin records.</summary>
public sealed class FaceCaptureSegmentRecord
{
    public required string Name { get; init; }
    public int Step { get; init; }
    public required string Phase { get; init; }
    public long StartMs { get; init; }
    public long EndMs { get; set; }
    public int FirstFrame { get; init; }
    public int FrameCount { get; set; }
}
