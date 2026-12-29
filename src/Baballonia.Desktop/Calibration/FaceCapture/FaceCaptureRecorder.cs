using Baballonia.CaptureBin.IO;
using Baballonia.Services;
using Baballonia.Services.events;
using OpenCvSharp;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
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
/// Frames arriving with no label (tutorials, prep countdowns) are dropped without cloning or locking.
/// Capture rate is capped (~30 fps by default) and JPEG encoding runs on a dedicated BelowNormal thread
/// with pooled Mats so live inference and the VR overlay stay smooth throughout long guided routines.
/// </summary>
public sealed class FaceCaptureRecorder : IAsyncDisposable
{
    private const int JpegQuality = 85;
    private const int MaxQueuedFrames = 8;
    private const int MaxPooledMats = 20;
    internal static readonly TimeSpan DefaultMinFrameInterval = TimeSpan.FromMilliseconds(33);

    private sealed record PendingFrame(CaptureFrameHeader Header, Mat Left, Mat Right);

    private readonly FaceCaptureSource _source;
    private readonly IFacePipelineEventBus _facePipelineEventBus;
    private readonly IEyePipelineEventBus _eyePipelineEventBus;
    private readonly long _minFrameIntervalTicks;

    // TryWrite rejects new pairs when the encoder falls behind. Never block the tracking loop.
    private readonly Channel<PendingFrame> _frames = Channel.CreateBounded<PendingFrame>(
        new BoundedChannelOptions(MaxQueuedFrames) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly ConcurrentBag<Mat> _matPool = new();
    private int _matPoolCount;

    private readonly object _pendingLock = new();
    private volatile FaceCaptureLabel? _activeLabel;
    private FaceCaptureLabel? _label;
    private Mat? _pendingRaw;
    private ulong _pendingRawTimestamp;
    private long _nextCaptureTicks;
    private int _queuedFrames;
    private Task? _writerTask;
    private int _frameCount;
    private int _droppedFrames;
    private bool _subscribed;

    public FaceCaptureRecorder(
        FaceCaptureSource source,
        string binPath,
        IFacePipelineEventBus facePipelineEventBus,
        IEyePipelineEventBus eyePipelineEventBus,
        TimeSpan? minFrameInterval = null)
    {
        _source = source;
        BinPath = binPath;
        _facePipelineEventBus = facePipelineEventBus;
        _eyePipelineEventBus = eyePipelineEventBus;
        var interval = minFrameInterval ?? DefaultMinFrameInterval;
        _minFrameIntervalTicks = interval > TimeSpan.Zero
            ? Math.Max(1L, (long)(interval.TotalSeconds * Stopwatch.Frequency))
            : 0L;
    }

    public string BinPath { get; }

    /// <summary>Frames accepted so far (labelled frames only).</summary>
    public int FrameCount => Volatile.Read(ref _frameCount);

    /// <summary>Frames skipped due to rate limiting or encoder backpressure.</summary>
    internal int DroppedFrames => Volatile.Read(ref _droppedFrames);

    /// <summary>Switch labels and return the first frame index for the new segment atomically.</summary>
    public int SetLabel(FaceCaptureLabel? label)
    {
        lock (_pendingLock)
        {
            if (_pendingRaw != null)
            {
                ReturnMat(_pendingRaw);
                _pendingRaw = null;
            }
            _label = label;
            _activeLabel = label;
            // Always allow the very first frame of a new prompt/phase immediately.
            Volatile.Write(ref _nextCaptureTicks, 0);
            return _frameCount;
        }
    }

    public void Start()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BinPath)!);
        var stream = new FileStream(BinPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _writerTask = completion.Task;

        // Keep CPU-heavy dual JPEG encoding off the ThreadPool and below inference/UI priority.
        var encoderThread = new Thread(() =>
        {
            try
            {
                WriteLoop(stream);
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "Guided face capture encoder"
        };
        encoderThread.Start();

        if (_source == FaceCaptureSource.FaceCamera)
        {
            _facePipelineEventBus.Subscribe<FacePipelineEvents.NewFrameEvent>(OnRawFaceFrame);
            _facePipelineEventBus.Subscribe<FacePipelineEvents.NewTransformedFrameEvent>(OnTransformedFaceFrame);
        }
        else
        {
            _eyePipelineEventBus.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnEyeFrame);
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
        DrainPool();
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
        Action<EyePipelineEvents.NewTransformedFrameEvent> onEye = e =>
        {
            // Raw camera input can arrive before there is a usable pair for calibration.
            if (!e.HasStaleEye && IsEyePair(e.image)) tcs.TrySetResult();
        };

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

        if (_source == FaceCaptureSource.FaceCamera)
        {
            _facePipelineEventBus.Unsubscribe<FacePipelineEvents.NewFrameEvent>(OnRawFaceFrame);
            _facePipelineEventBus.Unsubscribe<FacePipelineEvents.NewTransformedFrameEvent>(OnTransformedFaceFrame);
        }
        else
        {
            _eyePipelineEventBus.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnEyeFrame);
        }
    }

    private void WriteLoop(FileStream stream)
    {
        try
        {
            using (stream)
            {
                var reader = _frames.Reader;
                while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                {
                    while (reader.TryRead(out var pair))
                    {
                        Interlocked.Decrement(ref _queuedFrames);
                        try
                        {
                            CaptureBin.IO.CaptureBin.WriteFrame(stream, new Frame
                            {
                                Header = pair.Header,
                                LeftJpeg = Encode(pair.Left),
                                RightJpeg = Encode(pair.Right)
                            });
                        }
                        finally
                        {
                            ReturnMat(pair.Left);
                            ReturnMat(pair.Right);
                        }
                    }
                }
            }
        }
        finally
        {
            // An encoder or disk error can leave owned images waiting in the channel.
            _frames.Writer.TryComplete();
            while (_frames.Reader.TryRead(out var pair))
            {
                Interlocked.Decrement(ref _queuedFrames);
                ReturnMat(pair.Left);
                ReturnMat(pair.Right);
            }
        }
    }

    private bool ShouldSkipBeforeClone(long nowTicks)
    {
        if (_activeLabel == null)
            return true;

        if (_minFrameIntervalTicks > 0 && nowTicks < Volatile.Read(ref _nextCaptureTicks))
        {
            Interlocked.Increment(ref _droppedFrames);
            return true;
        }

        if (Volatile.Read(ref _queuedFrames) >= MaxQueuedFrames)
        {
            Interlocked.Increment(ref _droppedFrames);
            return true;
        }

        return false;
    }

    private Mat RentAndCopy(Mat source)
    {
        Mat dest;
        if (_matPool.TryTake(out var pooled))
        {
            Interlocked.Decrement(ref _matPoolCount);
            dest = pooled;
        }
        else
        {
            dest = new Mat();
        }
        source.CopyTo(dest);
        return dest;
    }

    private void ReturnMat(Mat mat)
    {
        if (mat.IsDisposed)
            return;

        if (Interlocked.Increment(ref _matPoolCount) <= MaxPooledMats)
        {
            _matPool.Add(mat);
        }
        else
        {
            Interlocked.Decrement(ref _matPoolCount);
            mat.Dispose();
        }
    }

    private void DrainPool()
    {
        while (_matPool.TryTake(out var mat))
        {
            Interlocked.Decrement(ref _matPoolCount);
            mat.Dispose();
        }
    }

    // The pipeline owns the input Mats. Snapshot them before returning from the callbacks,
    // skipping completely (no lock, no clone) when unlabelled, rate-limited, or backpressured.
    private void OnRawFaceFrame(FacePipelineEvents.NewFrameEvent e)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        if (ShouldSkipBeforeClone(nowTicks) || e.image == null || e.image.Empty())
            return;

        lock (_pendingLock)
        {
            if (_label == null)
                return;

            if (_pendingRaw != null)
                e.image.CopyTo(_pendingRaw);
            else
                _pendingRaw = RentAndCopy(e.image);
            _pendingRawTimestamp = NowMs();
        }
    }

    private void OnTransformedFaceFrame(FacePipelineEvents.NewTransformedFrameEvent e)
    {
        if (_activeLabel == null || e.image == null || e.image.Empty())
            return;

        lock (_pendingLock)
        {
            if (_label == null || _pendingRaw == null)
                return;

            var nowTicks = Stopwatch.GetTimestamp();
            if (Volatile.Read(ref _queuedFrames) >= MaxQueuedFrames)
            {
                ReturnMat(_pendingRaw);
                _pendingRaw = null;
                Interlocked.Increment(ref _droppedFrames);
                return;
            }

            var transformed = RentAndCopy(e.image);
            var raw = _pendingRaw;
            _pendingRaw = null;
            if (Enqueue(_label, raw, _pendingRawTimestamp, transformed, NowMs()) && _minFrameIntervalTicks > 0)
                Volatile.Write(ref _nextCaptureTicks, nowTicks + _minFrameIntervalTicks);
        }
    }

    private static bool IsEyePair(Mat? image) => image != null && !image.Empty() && image.Channels() == 2;

    private void OnEyeFrame(EyePipelineEvents.NewTransformedFrameEvent e)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        if (ShouldSkipBeforeClone(nowTicks) || e.HasStaleEye || !IsEyePair(e.image))
            return;

        lock (_pendingLock)
        {
            if (_label == null)
                return;

            var time = NowMs();
            // Split creates independent Mats. Eye calibration stores channel 1 as the left eye.
            var images = e.image.Split();
            if (Enqueue(_label, images[1], time, images[0], time) && _minFrameIntervalTicks > 0)
                Volatile.Write(ref _nextCaptureTicks, nowTicks + _minFrameIntervalTicks);
        }
    }

    private bool Enqueue(FaceCaptureLabel label, Mat left, ulong leftTimestamp, Mat right, ulong rightTimestamp)
    {
        var eye = label.EyeLabels;
        var header = new CaptureFrameHeader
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
            RoutineState = FaceCaptureFlags.Compose(label, _source == FaceCaptureSource.EyeCameras)
        };

        var pair = new PendingFrame(header, left, right);
        Interlocked.Increment(ref _queuedFrames);
        if (_frames.Writer.TryWrite(pair))
        {
            Interlocked.Increment(ref _frameCount);
            return true;
        }

        Interlocked.Decrement(ref _queuedFrames);
        Interlocked.Increment(ref _droppedFrames);
        ReturnMat(pair.Left);
        ReturnMat(pair.Right);
        return false;
    }

    private static byte[] Encode(Mat image)
    {
        Cv2.ImEncode(".jpg", image, out var buf, [(int)ImwriteFlags.JpegQuality, JpegQuality]);
        if (buf.Length == 0)
            throw new InvalidDataException("Could not encode guided capture frame.");
        return buf;
    }

    private static ulong NowMs() => (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds();
}
