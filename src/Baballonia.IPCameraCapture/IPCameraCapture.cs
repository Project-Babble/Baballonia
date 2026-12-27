using Baballonia.SDK;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System.Diagnostics;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.IPCameraCapture;

/// <summary>Read MJPEG directly into a reusable buffer and decode the newest complete image in each read.</summary>
public sealed class IpCameraCapture : Capture
{
    private readonly IpCameraCaptureOptions _options;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _diagnostics = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private CaptureConnectionState _state;
    private int _failures;
    private int _reconnects;
    private long _decodeErrors;
    private DateTimeOffset? _lastFailure;
    private string? _reason;
    private TimeSpan? _delay;
    private string? _cachedRawSource;
    private string _cachedSanitizedSource = "(invalid camera URL)";

    public IpCameraCapture(string url, ILogger<IpCameraCapture> logger)
        : this(url, logger, new IpCameraCaptureOptions()) { }

    public IpCameraCapture(string url, ILogger<IpCameraCapture> logger, IpCameraCaptureOptions options)
        : base(url, logger)
    {
        options.Validate();
        _options = options;
    }

    public override async Task<bool> StartCapture()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsDisposed) return false;
            if (_loop is { IsCompleted: false }) return true;
            if (!Uri.TryCreate(Source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                lock (_diagnostics)
                {
                    _state = CaptureConnectionState.Faulted;
                    _reason = "Camera URL must be an absolute HTTP or HTTPS address.";
                    _lastFailure = DateTimeOffset.UtcNow;
                }
                return false;
            }

            var cts = new CancellationTokenSource();
            _cts?.Dispose();
            _cts = cts;
            lock (_diagnostics)
            {
                _state = CaptureConnectionState.Connecting;
                _failures = 0;
                _delay = null;
            }
            _loop = Task.Run(() => RunAsync(uri, cts.Token));
            return true;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public override async Task<bool> StopCapture()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            _cts?.Cancel();
            if (_loop != null) await _loop.ConfigureAwait(false);
            return true;
        }
        finally
        {
            _loop = null;
            _cts?.Dispose();
            _cts = null;
            IsReady = false;
            ClearRawMat();
            lock (_diagnostics)
            {
                _state = CaptureConnectionState.Stopped;
                _delay = null;
            }
            _lifecycle.Release();
        }
    }

    public override void Dispose()
    {
        // Closing the SDK slot first prevents a concurrent start or late frame after disposal.
        base.Dispose();
        StopCapture().Wait(TimeSpan.FromSeconds(2));
    }

    public override CaptureDiagnostics GetDiagnostics()
    {
        var currentSource = Source;
        lock (_diagnostics)
        {
            if (!string.Equals(_cachedRawSource, currentSource, StringComparison.Ordinal))
            {
                _cachedSanitizedSource = Uri.TryCreate(currentSource, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                    ? new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.ToString()
                    : "(invalid camera URL)";
                _cachedRawSource = currentSource;
            }

            return new CaptureDiagnostics(_cachedSanitizedSource, _state, IsReady, FramesReceived, LastFrameReceivedUtc,
                _failures, _reconnects, _decodeErrors, _reason, _lastFailure, _delay);
        }
    }

    private async Task RunAsync(Uri uri, CancellationToken stop)
    {
        // Reuse capacity through reconnects, without reserving the frame limit for every camera.
        var buffer = new FrameBuffer(_options);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = _options.ConnectTimeout,
            MaxResponseDrainSize = 0
        }) { Timeout = _options.ConnectTimeout };

        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, stop)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    await using var stream = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
                    await ReadFramesAsync(stream, buffer, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    IsReady = false;
                    ClearRawMat();
                    // Do not put camera credentials or query strings into diagnostics.
                    string reason = ex switch
                    {
                        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
                        OperationCanceledException => "Connection timed out.",
                        TimeoutException or EndOfStreamException => ex.Message,
                        _ => ex.GetType().Name
                    };
                    TimeSpan delay;
                    lock (_diagnostics)
                    {
                        _state = CaptureConnectionState.Reconnecting;
                        _reconnects++;
                        _failures++;
                        _reason = reason;
                        _lastFailure = DateTimeOffset.UtcNow;
                        delay = TimeSpan.FromMilliseconds(Math.Min(_options.MaxReconnectDelay.TotalMilliseconds,
                            _options.InitialReconnectDelay.TotalMilliseconds * Math.Pow(2, Math.Min(30, _failures - 1))));
                        _delay = delay;
                    }
                    Logger.LogWarning("IP camera {Host} disconnected ({Reason}). Retrying in {Delay}.",
                        uri.Host, reason, delay);
                    await Task.Delay(delay, stop).ConfigureAwait(false);
                    lock (_diagnostics) _delay = null;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal sealed class FrameBuffer(IpCameraCaptureOptions options)
    {
        public byte[] Bytes { get; private set; } = [];

        public Memory<byte> PrepareRead(int count)
        {
            // Keep the same read size even when a partial JPEG spans multiple chunks.
            var length = Math.Min(options.ChunkBufferSize, options.MaxFrameBufferSize - count);
            if (Bytes.Length - count < length)
            {
                var capacity = Math.Max(count + length, Math.Max(32 * 1024, 2L * Bytes.Length));
                var next = GC.AllocateUninitializedArray<byte>((int)Math.Min(capacity, options.MaxFrameBufferSize));
                Bytes.AsSpan(0, count).CopyTo(next);
                Bytes = next;
            }
            return Bytes.AsMemory(count, length);
        }
    }

    private async Task ReadFramesAsync(Stream stream, FrameBuffer buffer, CancellationToken stop)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var readTimeoutTicks = Math.Max(1L, (long)(_options.ReadTimeout.TotalSeconds * Stopwatch.Frequency));
        var frameTimeoutTicks = Math.Max(1L, (long)(_options.FrameTimeout.TotalSeconds * Stopwatch.Frequency));
        var minTimeoutMs = Math.Min(_options.ReadTimeout.TotalMilliseconds, _options.FrameTimeout.TotalMilliseconds);
        var watchdogPeriodMs = (int)Math.Clamp(minTimeoutMs / 4.0, 15.0, 250.0);

        long deadlineTicks = long.MaxValue;
        using var watchdog = new Timer(_ =>
        {
            var deadline = Volatile.Read(ref deadlineTicks);
            if (deadline != long.MaxValue && Stopwatch.GetTimestamp() >= deadline)
            {
                try
                {
                    readCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }, null, watchdogPeriodMs, watchdogPeriodMs);

        var frameDeadlineTicks = Stopwatch.GetTimestamp() + frameTimeoutTicks;
        int count = 0;
        while (!stop.IsCancellationRequested)
        {
            // A camera trickling bytes indefinitely must not evade the complete-frame deadline.
            var now = Stopwatch.GetTimestamp();
            var remainingTicks = frameDeadlineTicks - now;
            if (remainingTicks <= 0) throw Stall(count);

            var readDeadlineTicks = now + Math.Min(remainingTicks, readTimeoutTicks);
            Volatile.Write(ref deadlineTicks, readDeadlineTicks);
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.PrepareRead(count), readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                throw Stall(count);
            }
            finally
            {
                Volatile.Write(ref deadlineTicks, long.MaxValue);
            }

            if (read == 0) throw new EndOfStreamException("Camera stream ended (EOF).");

            var frame = ParseLatest(buffer.Bytes, ref count, read);
            if (frame == null) continue;
            frameDeadlineTicks = Stopwatch.GetTimestamp() + frameTimeoutTicks;
            if (!IsReady)
            {
                lock (_diagnostics)
                {
                    _state = CaptureConnectionState.Streaming;
                    _failures = 0;
                    IsReady = true;
                }
            }
            SetRawMat(frame);
        }

        static TimeoutException Stall(int count) =>
            new(count >= 2 ? "Partial JPEG frame stalled." : "Camera stream stalled.");
    }

    private Mat? ParseLatest(byte[] buffer, ref int count, int read)
    {
        // The retained prefix is either a partial JPEG, one possible marker byte or empty.
        // Search only the new bytes and the previous byte, even on very fragmented reads.
        Span<byte> data = buffer.AsSpan(0, count + read);
        int offset = Math.Max(0, count - 1);
        int start = count >= 2 ? 0 : -1;
        Span<byte> latest = default;
        while (offset < data.Length)
        {
            int next = data[offset..].IndexOf((byte)0xff);
            if (next < 0) break;
            int marker = offset + next;
            if (marker + 1 == data.Length) break;
            offset = marker + 1;
            if (data[offset] == 0xd8)
            {
                if (start >= 0) RecordDecodeError();
                start = marker;
            }
            else if (data[offset] == 0xd9 && start >= 0)
            {
                var jpeg = data[start..(offset + 1)];
                if (jpeg.Length < 10) RecordDecodeError();
                else latest = jpeg;
                start = -1;
            }
        }

        Mat? frame = null;
        if (!latest.IsEmpty)
        {
            try
            {
                frame = Cv2.ImDecode(latest, PreferGrayscale ? ImreadModes.Grayscale : ImreadModes.Color);
                if (frame.Empty())
                {
                    frame.Dispose();
                    frame = null;
                }
            }
            catch (OpenCVException)
            {
                frame?.Dispose();
                frame = null;
            }
            if (frame == null) RecordDecodeError();
        }

        if (start == 0 && data.Length == _options.MaxFrameBufferSize)
        {
            RecordDecodeError();
            start = -1;
        }
        count = start >= 0 ? data.Length - start : data[^1] == 0xff ? 1 : 0;
        if (count > 0 && start != 0) data[^count..].CopyTo(data);
        return frame;
    }

    private void RecordDecodeError()
    {
        lock (_diagnostics) _decodeErrors++;
    }
}
