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
    private Mat? _recycledMat1;
    private Mat? _recycledMat2;
    private readonly object _rawMatLock = new();
    private readonly ManualResetEvent _frameReady = new(false);
    private volatile bool _disposed;
    private volatile bool _isReady;
    private volatile bool _preferGrayscale;
    private long _framesReceived;
    private long _lastFrameReceivedUtcTicks;

    /// <summary>
    /// Signalled while the latest frame is waiting for acquisition. Borrowed by consumers,
    /// owned by this capture. A waiter may also wake when the capture shuts down.
    /// </summary>
    public WaitHandle FrameWaitHandle => _frameReady;
    public bool HasPendingFrame => Volatile.Read(ref _rawMat) is not null;
    protected bool PreferGrayscale => _preferGrayscale;
    public void SetPreferGrayscale(bool preferGrayscale) => _preferGrayscale = preferGrayscale;
    protected virtual bool EnableMatRecycling => false;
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

    protected Mat? RentRecycledMat()
    {
        if (!EnableMatRecycling) return null;
        lock (_rawMatLock)
        {
            if (_recycledMat1 is { } first)
            {
                _recycledMat1 = null;
                return first;
            }
            if (_recycledMat2 is { } second)
            {
                _recycledMat2 = null;
                return second;
            }
            return null;
        }
    }

    private Mat? TryStoreRecycledLocked(Mat mat)
    {
        if (_disposed)
            return mat;
        if (ReferenceEquals(_rawMat, mat) || ReferenceEquals(_recycledMat1, mat) || ReferenceEquals(_recycledMat2, mat))
            return null;
        if (_recycledMat1 is null)
        {
            _recycledMat1 = mat;
            return null;
        }
        if (_recycledMat2 is null)
        {
            _recycledMat2 = mat;
            return null;
        }

        var evicted = _recycledMat1;
        _recycledMat1 = mat;
        return evicted;
    }

    public void RecycleRawMat(Mat mat)
    {
        if (!EnableMatRecycling || mat.IsDisposed || mat.IsSubmatrix())
        {
            mat.Dispose();
            return;
        }

        Mat? replaced;
        lock (_rawMatLock)
        {
            replaced = TryStoreRecycledLocked(mat);
        }
        replaced?.Dispose();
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

                if (dropped != null && EnableMatRecycling && !dropped.IsDisposed && !dropped.IsSubmatrix())
                    dropped = TryStoreRecycledLocked(dropped);
            }
        }
        dropped?.Dispose();
    }

    protected void ClearRawMat()
    {
        Mat? raw;
        Mat? recycled1;
        Mat? recycled2;
        lock (_rawMatLock)
        {
            raw = _rawMat;
            _rawMat = null;
            if (raw != null && !_disposed) _frameReady.Reset();
            recycled1 = _recycledMat1;
            _recycledMat1 = null;
            recycled2 = _recycledMat2;
            _recycledMat2 = null;
        }
        raw?.Dispose();
        recycled1?.Dispose();
        recycled2?.Dispose();
    }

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
            _recycledMat1?.Dispose();
            _recycledMat1 = null;
            _recycledMat2?.Dispose();
            _recycledMat2 = null;
        }
    }
}
