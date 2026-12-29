using System.Diagnostics;
using Baballonia.SDK;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.OpenCVCapture;

public sealed record OpenCvCaptureOptions
{
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan ReadHangTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int ConsecutiveFailureReopenThreshold { get; init; } = 15;
    public TimeSpan InitialReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);
    public int InitialReadBackoffMs { get; init; } = 10;
    public int MaxReadBackoffMs { get; init; } = 250;
}

internal interface IOpenCvVideoCapture : IDisposable
{
    bool IsOpened { get; }
    void Configure();
    bool Read(Mat frame);
}

internal sealed class NativeOpenCvVideoCapture(VideoCapture inner) : IOpenCvVideoCapture
{
    public bool IsOpened => inner.IsOpened();

    public void Configure()
    {
        inner.ConvertRgb = true;
        inner.BufferSize = 1;
    }

    public bool Read(Mat frame) => inner.Read(frame);

    public void Dispose() => inner.Dispose();
}

/// <summary>
/// Wrapper class for OpenCV with stall/freeze watchdog and automatic capture reopen recovery.
/// </summary>
public sealed class OpenCvCapture : Capture
{
    private static readonly VideoCaptureAPIs PreferredBackend;

    private readonly OpenCvCaptureOptions _options;
    private readonly Func<string, bool, int, IOpenCvVideoCapture> _captureFactory;
    private readonly object _lifecycle = new();
    private readonly object _diagnostics = new();
    private ManualResetEventSlim _stopSignal = new(false);
    private Timer? _watchdog;
    private ReaderSession? _activeSession;
    private volatile bool _stopRequested;

    private CaptureConnectionState _state;
    private int _failures;
    private int _reconnects;
    private DateTimeOffset? _lastFailure;
    private string? _reason;
    private TimeSpan? _delay;

    private sealed class ReaderSession
    {
        public Thread? Thread;
        public long InReadSinceTicks;
        public volatile bool Abandoned;
    }

    protected override bool EnableMatRecycling => true;

    static OpenCvCapture()
    {
        // Choose the most appropriate backend based on the detected OS
        // This is needed to handle concurrent camera access
        if (OperatingSystem.IsWindows())
        {
            PreferredBackend = VideoCaptureAPIs.DSHOW;
        }
        else if (OperatingSystem.IsLinux())
        {
            PreferredBackend = VideoCaptureAPIs.GSTREAMER;
        }
        else if (OperatingSystem.IsMacOS())
        {
            PreferredBackend = VideoCaptureAPIs.AVFOUNDATION;
        }
        else
        {
            // Fallback to ANY which lets OpenCV choose
            PreferredBackend = VideoCaptureAPIs.ANY;
        }
    }

    public OpenCvCapture(string source, ILogger<OpenCvCapture> logger)
        : this(source, logger, new OpenCvCaptureOptions(), CreateNativeCapture)
    {
    }

    internal OpenCvCapture(
        string source,
        ILogger<OpenCvCapture> logger,
        OpenCvCaptureOptions options,
        Func<string, bool, int, IOpenCvVideoCapture> captureFactory)
        : base(source, logger)
    {
        _options = options;
        _captureFactory = captureFactory;
    }

    private static IOpenCvVideoCapture CreateNativeCapture(string source, bool isLocal, int index) =>
        new NativeOpenCvVideoCapture(isLocal
            ? VideoCapture.FromCamera(index, PreferredBackend)
            : new VideoCapture(source));

    public override CaptureDiagnostics GetDiagnostics()
    {
        lock (_diagnostics)
        {
            return new CaptureDiagnostics(
                Source,
                _state,
                IsReady,
                FramesReceived,
                LastFrameReceivedUtc,
                _failures,
                _reconnects,
                0,
                _reason,
                _lastFailure,
                _delay);
        }
    }

    public override Task<bool> StartCapture()
    {
        lock (_lifecycle)
        {
            if (IsDisposed) return Task.FromResult(false);
            if (_activeSession?.Thread?.IsAlive == true && !_activeSession.Abandoned)
                return Task.FromResult(IsReady);

            _stopRequested = false;
            _stopSignal.Reset();
            lock (_diagnostics)
            {
                _state = CaptureConnectionState.Connecting;
                _failures = 0;
                _delay = null;
            }

            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            StartSessionLocked(opened, initialDelay: TimeSpan.Zero);
            StartWatchdogLocked();
            return opened.Task;
        }
    }

    private void StartSessionLocked(TaskCompletionSource<bool>? initialOpened, TimeSpan initialDelay)
    {
        var session = new ReaderSession();
        var thread = new Thread(() => ReadFrames(session, initialOpened, initialDelay))
        {
            IsBackground = true,
            Name = "OpenCV capture"
        };
        session.Thread = thread;
        _activeSession = session;
        thread.Start();
    }

    private void StartWatchdogLocked()
    {
        _watchdog?.Dispose();
        if (_options.ReadHangTimeout <= TimeSpan.Zero)
            return;

        var periodMs = (int)Math.Clamp(_options.ReadHangTimeout.TotalMilliseconds / 4.0, 20.0, 500.0);
        _watchdog = new Timer(_ => CheckForHungRead(), null, periodMs, periodMs);
    }

    private void CheckForHungRead()
    {
        if (_stopRequested || IsDisposed)
            return;

        var hangTicks = Math.Max(1L, (long)(_options.ReadHangTimeout.TotalSeconds * Stopwatch.Frequency));
        TimeSpan reconnectDelay;
        lock (_lifecycle)
        {
            if (_stopRequested || IsDisposed)
                return;

            var session = _activeSession;
            if (session == null || session.Abandoned)
                return;

            var readStarted = Volatile.Read(ref session.InReadSinceTicks);
            if (readStarted == 0 || Stopwatch.GetTimestamp() - readStarted < hangTicks)
                return;

            // Retire the wedged worker without racing native Dispose against its blocked Read().
            session.Abandoned = true;
            IsReady = false;
            ClearRawMat();
            reconnectDelay = RecordReconnect("Camera read timed out.");
            Logger.LogWarning("OpenCV camera {Source} stalled in Read() for over {Timeout}; reopening in {Delay}.",
                Source, _options.ReadHangTimeout, reconnectDelay);
            StartSessionLocked(initialOpened: null, initialDelay: reconnectDelay);
        }
    }

    private TimeSpan RecordReconnect(string reason)
    {
        lock (_diagnostics)
        {
            _state = CaptureConnectionState.Reconnecting;
            _reconnects++;
            _failures++;
            _reason = reason;
            _lastFailure = DateTimeOffset.UtcNow;
            var delayMs = Math.Min(
                _options.MaxReconnectDelay.TotalMilliseconds,
                _options.InitialReconnectDelay.TotalMilliseconds * Math.Pow(2, Math.Min(10, _failures - 1)));
            var delay = TimeSpan.FromMilliseconds(Math.Max(1.0, delayMs));
            _delay = delay;
            return delay;
        }
    }

    private bool WaitForStopOrDelay(ReaderSession session, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
            return _stopRequested || session.Abandoned;

        var ms = (int)Math.Ceiling(delay.TotalMilliseconds);
        try
        {
            _stopSignal.Wait(ms);
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
        return _stopRequested || session.Abandoned;
    }

    private void ReadFrames(ReaderSession session, TaskCompletionSource<bool>? opened, TimeSpan initialDelay)
    {
        // The reader owns each native handle, including release. Never race a blocked native Read with Dispose.
        Mat? frame = null;
        try
        {
            const string prefix = "/dev/video";
            var local = int.TryParse(Source, out var index) ||
                        (Source.StartsWith(prefix, StringComparison.Ordinal) &&
                         int.TryParse(Source.AsSpan(prefix.Length), out index));

            if (initialDelay > TimeSpan.Zero && WaitForStopOrDelay(session, initialDelay))
                return;

            var stallTicks = Math.Max(1L, (long)(_options.StallTimeout.TotalSeconds * Stopwatch.Frequency));
            var initialOpenHandled = opened == null;

            while (!_stopRequested && !session.Abandoned)
            {
                IOpenCvVideoCapture? capture = null;
                try
                {
                    lock (_diagnostics)
                    {
                        _state = initialOpenHandled
                            ? CaptureConnectionState.Reconnecting
                            : CaptureConnectionState.Connecting;
                        _delay = null;
                    }

                    capture = _captureFactory(Source, local, index);
                    if (_stopRequested || session.Abandoned || (local && !capture.IsOpened))
                    {
                        capture.Dispose();
                        capture = null;

                        if (!initialOpenHandled)
                        {
                            // Preserve original StartCapture() contract when initial local open fails.
                            opened?.TrySetResult(false);
                            return;
                        }

                        var reopenDelay = RecordReconnect("Failed to reopen camera.");
                        Logger.LogWarning("OpenCV camera {Source} could not reopen. Retrying in {Delay}.",
                            Source, reopenDelay);
                        if (WaitForStopOrDelay(session, reopenDelay))
                            return;
                        continue;
                    }

                    // Some streaming sources only start delivering after the first Read.
                    capture.Configure();
                    if (!initialOpenHandled)
                    {
                        initialOpenHandled = true;
                        opened?.TrySetResult(true);
                    }

                    var backoffMs = Math.Max(1, _options.InitialReadBackoffMs);
                    var maxBackoffMs = Math.Max(backoffMs, _options.MaxReadBackoffMs);
                    var consecutiveFailures = 0;
                    var lastGoodTicks = Stopwatch.GetTimestamp();
                    var needsReopen = false;
                    var reopenReason = "Camera feed stalled.";

                    while (!_stopRequested && !session.Abandoned)
                    {
                        // Reuse an empty or recycled destination when available. A successful hand-off
                        // gives the consumer exclusive ownership until recycled back.
                        frame ??= RentRecycledMat() ?? new Mat();
                        var gotFrame = false;
                        try
                        {
                            Volatile.Write(ref session.InReadSinceTicks, Stopwatch.GetTimestamp());
                            gotFrame = capture.Read(frame) && !frame.Empty();
                        }
                        catch (OpenCVException ex)
                        {
                            if (IsReady) Logger.LogWarning(ex, "Camera read failed");
                            reopenReason = ex.Message;
                        }
                        finally
                        {
                            Volatile.Write(ref session.InReadSinceTicks, 0);
                        }

                        if (_stopRequested || session.Abandoned)
                            break;

                        if (gotFrame)
                        {
                            backoffMs = Math.Max(1, _options.InitialReadBackoffMs);
                            consecutiveFailures = 0;
                            lastGoodTicks = Stopwatch.GetTimestamp();
                            IsReady = true;
                            lock (_diagnostics)
                            {
                                _state = CaptureConnectionState.Streaming;
                                _failures = 0;
                                _reason = null;
                                _delay = null;
                            }
                            SetRawMat(frame);
                            frame = null;
                            continue;
                        }

                        consecutiveFailures++;
                        if (IsReady)
                        {
                            IsReady = false;
                            ClearRawMat();
                        }

                        var elapsedTicks = Stopwatch.GetTimestamp() - lastGoodTicks;
                        if (consecutiveFailures >= _options.ConsecutiveFailureReopenThreshold ||
                            elapsedTicks >= stallTicks)
                        {
                            needsReopen = true;
                            break;
                        }

                        if (WaitForStopOrDelay(session, TimeSpan.FromMilliseconds(backoffMs)))
                            break;
                        backoffMs = Math.Min(maxBackoffMs, backoffMs * 2);
                    }

                    if (needsReopen && !_stopRequested && !session.Abandoned)
                    {
                        capture.Dispose();
                        capture = null;
                        var delay = RecordReconnect(reopenReason);
                        Logger.LogWarning("OpenCV camera {Source} stalled ({Reason}). Reopening in {Delay}.",
                            Source, reopenReason, delay);
                        if (WaitForStopOrDelay(session, delay))
                            return;
                    }
                }
                catch (Exception ex)
                {
                    if (!initialOpenHandled)
                    {
                        Logger.LogError(ex, "OpenCV capture failed");
                        opened?.TrySetResult(false);
                        return;
                    }

                    IsReady = false;
                    ClearRawMat();
                    var delay = RecordReconnect(ex.Message);
                    Logger.LogWarning(ex, "OpenCV camera {Source} failed; reopening in {Delay}.", Source, delay);
                    if (WaitForStopOrDelay(session, delay))
                        return;
                }
                finally
                {
                    Volatile.Write(ref session.InReadSinceTicks, 0);
                    capture?.Dispose();
                }
            }
        }
        finally
        {
            frame?.Dispose();
            if (!session.Abandoned)
            {
                IsReady = false;
                ClearRawMat();
            }
            opened?.TrySetResult(false);
        }
    }

    public override Task<bool> StopCapture()
    {
        Thread? threadToJoin;
        lock (_lifecycle)
        {
            _stopRequested = true;
            _watchdog?.Dispose();
            _watchdog = null;
            if (_activeSession != null)
                _activeSession.Abandoned = true;
            threadToJoin = _activeSession?.Thread;
            _activeSession = null;
            _stopSignal.Set();
            IsReady = false;
            ClearRawMat();
            lock (_diagnostics)
            {
                _state = CaptureConnectionState.Stopped;
                _delay = null;
            }
        }

        // Native drivers can block indefinitely. The background reader closes its handle on exit.
        return Task.FromResult(threadToJoin == null || threadToJoin.Join(250));
    }

    public override void Dispose()
    {
        if (!_stopRequested) StopCapture();
        lock (_lifecycle)
        {
            if (_activeSession?.Thread?.IsAlive != true)
            {
                _stopSignal.Dispose();
            }
        }
        base.Dispose();
    }
}
