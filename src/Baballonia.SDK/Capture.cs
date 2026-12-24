using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System.Threading;

namespace Baballonia.SDK;

/// <summary>
/// Defines custom camera stream behavior
/// </summary>
public abstract class Capture(string source, ILogger logger) : IDisposable
{
    protected ILogger Logger = logger;
    private Mat? _rawMat;
    private readonly object _rawMatLock = new();
    private readonly ManualResetEvent _frameReady = new(false);
    private volatile bool _disposed;
    private volatile bool _isReady;
    private long _framesReceived;
    private long _lastFrameReceivedUtcTicks;

    /// <summary>
    /// Signalled while the latest frame is waiting for acquisition. Borrowed by consumers,
    /// owned by this capture. A waiter may also wake when the capture shuts down.
    /// </summary>
    public WaitHandle FrameWaitHandle => _frameReady;
    public bool IsDisposed => _disposed;
    public long FramesReceived => Volatile.Read(ref _framesReceived);
    public DateTimeOffset? LastFrameReceivedUtc
    {
        get
        {
            var ticks = Volatile.Read(ref _lastFrameReceivedUtcTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Where this Capture source is currently pulling data from
    /// </summary>
    public string Source { get; set; } = source;

    /// <summary>
    /// Represents the incoming frame data for this capture source.
    /// Will be `dimension` in BGR color space. <br/>
    /// Acquiring this value the caller takes ownership of the Mat object and sets the internal reference to null. <br/>
    /// Thread safe
    /// </summary>
    public Mat? AcquireRawMat()
    {
        lock (_rawMatLock)
        {
            var result = _rawMat;
            if (result == null) return null;
            _rawMat = null;
            _frameReady.Reset();
            return result;
        }
    }

    /// <summary>
    /// Sets current Mat object that can be acquired by someone else. <br/>
    /// The caller gives up the responsibility for the object <br/>
    /// It is prohibited to use the value object after calling this method <br/>
    /// Thread safe
    /// </summary>
    /// <param name="value">value</param>
    protected void SetRawMat(Mat value)
    {
        Mat? dropped;
        lock (_rawMatLock)
        {
            if (ReferenceEquals(_rawMat, value)) return;

            if (_disposed)
            {
                // A backend may finish reading a frame after StopCapture was requested.
                dropped = value;
            }
            else
            {
                dropped = _rawMat;
                _rawMat = value;
                Volatile.Write(ref _lastFrameReceivedUtcTicks, DateTime.UtcNow.Ticks);
                Volatile.Write(ref _framesReceived, _framesReceived + 1);
                // Keep one slot. Replacement leaves the signal set, even under overload.
                if (dropped == null) _frameReady.Set();
            }
        }
        dropped?.Dispose();
    }

    protected void ClearRawMat() => AcquireRawMat()?.Dispose();

    /// <summary>
    /// Is this Capture source ready to produce data?
    /// </summary>
    public bool IsReady
    {
        get => _isReady && !_disposed;
        protected set => _isReady = value;
    }

    public virtual CaptureDiagnostics GetDiagnostics()
    {
        var ready = IsReady;
        return new CaptureDiagnostics(Source,
            ready ? CaptureConnectionState.Streaming : CaptureConnectionState.Stopped,
            ready, FramesReceived, LastFrameReceivedUtc, ConsecutiveFailures: 0,
            ReconnectAttempts: 0, DecodeErrors: 0, LastFailureReason: null,
            LastFailureUtc: null, NextRetryDelay: null);
    }

    /// <summary>
    /// Start Capture on this source
    /// </summary>
    /// <returns></returns>
    public abstract Task<bool> StartCapture();

    /// <summary>
    /// Stop Capture on this source
    /// </summary>
    /// <returns></returns>
    public abstract Task<bool> StopCapture();

    public virtual void Dispose()
    {
        lock (_rawMatLock)
        {
            if (_disposed) return;
            _disposed = true;
            _frameReady.Set();
            _frameReady.Dispose();
            _rawMat?.Dispose();
            _rawMat = null;
        }
    }
}
