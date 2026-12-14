using Baballonia.CaptureBin.IO;
using Baballonia.Services;
using Baballonia.Services.events;
using OpenCvSharp;
using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration.FaceCapture;

/// <summary>
/// Phase of the guided sequence a frame was captured in. Stored in <see cref="FaceCaptureFlags.PhaseMask"/>.
/// </summary>
public enum FaceCapturePhase : uint
{
    None = 0,
    Hold = 1,         // pose held (Python log name: the step id)
    Relax = 2,        // return to neutral after a hold ("Neutral")
    AlternateOn = 3,  // pose half of an alternate cycle (the step id)
    AlternateOff = 4, // neutral half of an alternate cycle ("Neutral_alt")
    Warmup = 5,       // first pose half of an alternate step, user still transitioning ("<id>_warmup")
    Freeform = 6      // unlabelled free play ("Freeform")
}

/// <summary>
/// <see cref="CaptureFrameHeader.RoutineState"/> layout for guided face capture bins. Reuses the shared
/// <see cref="CaptureFlags"/> bits where their meaning carries over; the manifest documents this too.
/// </summary>
public static class FaceCaptureFlags
{
    /// <summary>Bits 0-7: 1-based step number in the manifest's step list, 0 when not tied to a step (freeform).</summary>
    public const uint StepMask = 0xFFu;

    /// <summary>Bits 8-11: <see cref="FaceCapturePhase"/>.</summary>
    public const int PhaseShift = 8;
    public const uint PhaseMask = 0xFu << PhaseShift;

    /// <summary>Bit 12: set for the eye/brow routine, clear for the mouth routine.</summary>
    public const uint EyeBrowRoutine = CaptureFlags.FLAG_ROUTINE_13;

    /// <summary>Version bit 2 marks guided face capture data (eye calibration bins use version bit 1).</summary>
    public const uint Version = CaptureFlags.FLAG_VERSION_BIT2;

    public static uint Compose(FaceCaptureLabel label, bool eyeBrowRoutine)
    {
        var flags = Version
                    | ((uint)label.StepNumber & StepMask)
                    | (((uint)label.Phase << PhaseShift) & PhaseMask);
        if (eyeBrowRoutine) flags |= EyeBrowRoutine;
        if (label.Phase != FaceCapturePhase.Warmup) flags |= CaptureFlags.FLAG_GOOD_DATA;
        if (label.Phase is FaceCapturePhase.Relax or FaceCapturePhase.AlternateOff) flags |= CaptureFlags.FLAG_RESTING;
        if (label.InMovement) flags |= CaptureFlags.FLAG_IN_MOVEMENT;
        return flags;
    }
}

public sealed record FaceCaptureLabel(
    int StepNumber,
    FaceCapturePhase Phase,
    EyeHeaderLabels? EyeLabels,
    bool InMovement);

/// <summary>
/// Records frames from the face or eye pipeline into a capture .bin while a label is set.
/// Frames arriving with no label (tutorials, prep countdowns) are dropped.
/// </summary>
public sealed class FaceCaptureRecorder(
    FaceCaptureSource source,
    string binPath,
    IFacePipelineEventBus facePipelineEventBus,
    IEyePipelineEventBus eyePipelineEventBus) : IAsyncDisposable
{
    private const int JpegQuality = 85;

    private readonly Channel<Frame> _frames = Channel.CreateUnbounded<Frame>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly object _pendingLock = new();
    private FaceCaptureLabel? _label;
    private byte[]? _pendingRawJpeg;
    private ulong _pendingRawTimestamp;
    private Task? _writerTask;
    private int _frameCount;
    private bool _subscribed;

    public string BinPath { get; } = binPath;

    /// <summary>Frames accepted so far (labelled frames only).</summary>
    public int FrameCount => Volatile.Read(ref _frameCount);

    public void SetLabel(FaceCaptureLabel? label) => Volatile.Write(ref _label, label);

    public void Start()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BinPath)!);
        var stream = new FileStream(BinPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        _writerTask = Task.Run(() => WriteLoopAsync(stream));

        if (source == FaceCaptureSource.FaceCamera)
        {
            facePipelineEventBus.Subscribe<FacePipelineEvents.NewFrameEvent>(OnRawFaceFrame);
            facePipelineEventBus.Subscribe<FacePipelineEvents.NewTransformedFrameEvent>(OnTransformedFaceFrame);
        }
        else
        {
            eyePipelineEventBus.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnEyeFrame);
        }

        _subscribed = true;
    }

    /// <summary>Stops recording and flushes every queued frame to disk.</summary>
    public async Task StopAsync()
    {
        SetLabel(null);
        Unsubscribe();
        _frames.Writer.TryComplete();
        if (_writerTask != null)
            await _writerTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>
    /// Waits for the pipeline that feeds <paramref name="source"/> to publish a frame,
    /// i.e. checks the camera a capture depends on is actually running.
    /// </summary>
    public static async Task<bool> WaitForFrameAsync(FaceCaptureSource source,
        IFacePipelineEventBus faceBus, IEyePipelineEventBus eyeBus, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<FacePipelineEvents.NewFrameEvent> onFace = _ => tcs.TrySetResult();
        Action<EyePipelineEvents.NewFrameEvent> onEye = _ => tcs.TrySetResult();

        if (source == FaceCaptureSource.FaceCamera) faceBus.Subscribe(onFace);
        else eyeBus.Subscribe(onEye);
        try
        {
            await tcs.Task.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            if (source == FaceCaptureSource.FaceCamera) faceBus.Unsubscribe(onFace);
            else eyeBus.Unsubscribe(onEye);
        }
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;

        if (source == FaceCaptureSource.FaceCamera)
        {
            facePipelineEventBus.Unsubscribe<FacePipelineEvents.NewFrameEvent>(OnRawFaceFrame);
            facePipelineEventBus.Unsubscribe<FacePipelineEvents.NewTransformedFrameEvent>(OnTransformedFaceFrame);
        }
        else
        {
            eyePipelineEventBus.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnEyeFrame);
        }
    }

    private async Task WriteLoopAsync(FileStream stream)
    {
        await using (stream)
        {
            await foreach (var frame in _frames.Reader.ReadAllAsync())
                CaptureBin.IO.CaptureBin.WriteFrame(stream, frame);
        }
    }

    // The face pipeline publishes the raw frame and then its transformed version synchronously
    // on the same thread, and disposes the Mats right after, so both are encoded in the callbacks.
    private void OnRawFaceFrame(FacePipelineEvents.NewFrameEvent e)
    {
        if (Volatile.Read(ref _label) == null || e.image == null || e.image.Empty())
            return;

        var jpeg = Encode(e.image);
        lock (_pendingLock)
        {
            _pendingRawJpeg = jpeg;
            _pendingRawTimestamp = NowMs();
        }
    }

    private void OnTransformedFaceFrame(FacePipelineEvents.NewTransformedFrameEvent e)
    {
        var label = Volatile.Read(ref _label);
        if (label == null || e.image == null || e.image.Empty())
            return;

        byte[]? raw;
        ulong rawTimestamp;
        lock (_pendingLock)
        {
            raw = _pendingRawJpeg;
            rawTimestamp = _pendingRawTimestamp;
            _pendingRawJpeg = null;
        }

        if (raw == null)
            return;

        Enqueue(label, raw, rawTimestamp, Encode(e.image), NowMs());
    }

    private void OnEyeFrame(EyePipelineEvents.NewTransformedFrameEvent e)
    {
        var label = Volatile.Read(ref _label);
        if (label == null || e.image == null || e.image.Empty())
            return;

        var images = e.image.Split();
        try
        {
            if (images.Length < 2)
                return;

            // Same channel order as the eye calibration steps: [1] is the left eye
            var time = NowMs();
            Enqueue(label, Encode(images[1]), time, Encode(images[0]), time);
        }
        finally
        {
            foreach (var image in images)
                image.Dispose();
        }
    }

    private void Enqueue(FaceCaptureLabel label, byte[] left, ulong leftTimestamp, byte[] right, ulong rightTimestamp)
    {
        var eye = label.EyeLabels;
        var frame = new Frame
        {
            Header = new CaptureFrameHeader
            {
                RoutineLeftLid = eye?.Lid ?? 0,
                RoutineRightLid = eye?.Lid ?? 0,
                RoutineBrowRaise = eye?.BrowRaise ?? 0,
                RoutineBrowAngry = eye?.BrowAngry ?? 0,
                RoutineWiden = eye?.Widen ?? 0,
                RoutineSquint = eye?.Squint ?? 0,
                Timestamp = NowMs(),
                TimestampLeft = leftTimestamp,
                TimestampRight = rightTimestamp,
                RoutineState = FaceCaptureFlags.Compose(label, source == FaceCaptureSource.EyeCameras),
                JpegDataLeftLength = (uint)left.Length,
                JpegDataRightLength = (uint)right.Length
            },
            LeftJpeg = left,
            RightJpeg = right
        };

        if (_frames.Writer.TryWrite(frame))
            Interlocked.Increment(ref _frameCount);
    }

    private static byte[] Encode(Mat image)
    {
        Cv2.ImEncode(".jpg", image, out var buf, [(int)ImwriteFlags.JpegQuality, JpegQuality]);
        return buf;
    }

    private static ulong NowMs() => (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds();
}
