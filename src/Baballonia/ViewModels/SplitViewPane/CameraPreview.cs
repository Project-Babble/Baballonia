using System;
using System.Diagnostics;
using System.Threading;
using Baballonia.Services;
using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;
using OpenCvSharp;

namespace Baballonia.ViewModels.SplitViewPane;

// One subscription per visible camera. Changing mode starts a new subscription so an
// already queued UI callback can never present an old crop or a previous camera's frame.
internal sealed class CameraPreview : IDisposable
{
    private readonly Camera _camera;
    private readonly Action<Mat> _present;
    private readonly Action<Action> _post;
    private readonly Action _showLatest;
    private readonly Action _unsubscribe;
    private volatile bool _stopped;
    private long _lastTick;
    private Mat? _pending;
    private Mat? _spare;

    public bool IsCropMode { get; }

    public CameraPreview(IEventBus bus, Camera camera, bool isCropMode, Action<Mat> present, Action<Action> post)
        : this(bus, camera, isCropMode, present, post, usePlanarEyeEvents: false)
    {
    }

    public CameraPreview(
        IEventBus bus,
        Camera camera,
        bool isCropMode,
        Action<Mat> present,
        Action<Action> post,
        bool usePlanarEyeEvents)
    {
        _camera = camera;
        IsCropMode = isCropMode;
        _present = present;
        _post = post;
        _showLatest = ShowLatest;
        _unsubscribe = (camera, isCropMode, usePlanarEyeEvents) switch
        {
            (Camera.Face, true, _) => Subscribe<FacePipelineEvents.NewFrameEvent>(bus, e => Queue(e.image)),
            (Camera.Face, false, _) => Subscribe<FacePipelineEvents.NewTransformedFrameEvent>(bus, e => Queue(e.image)),
            (_, true, _) => Subscribe<EyePipelineEvents.NewFrameEvent>(bus, e => Queue(e.image)),
            (Camera.Left, false, true) => Subscribe<EyePipelineEvents.NewTransformedPlanesEvent>(bus, e => QueuePlane(e.Left)),
            (Camera.Right, false, true) => Subscribe<EyePipelineEvents.NewTransformedPlanesEvent>(bus, e => QueuePlane(e.Right)),
            (_, false, _) => Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(bus, e => Queue(e.image))
        };
    }

    private static Action Subscribe<T>(IEventBus bus, Action<T> handler)
    {
        bus.Subscribe(handler);
        return () => bus.Unsubscribe(handler);
    }

    private void Queue(Mat source)
    {
        // The producer owns the source only for the duration of the event. Copy only
        // the selected camera at preview rate, without waiting for the UI.
        var now = Stopwatch.GetTimestamp();
        if (_stopped || now - _lastTick < Stopwatch.Frequency / 30 || source.Empty())
            return;
        _lastTick = now;

        var copy = Interlocked.Exchange(ref _spare, null) ?? new Mat();
        try
        {
            if (_camera == Camera.Face)
                source.CopyTo(copy);
            else if (source.Channels() == 2)
                Cv2.ExtractChannel(source, copy, _camera == Camera.Left ? 0 : 1);
            else
            {
                int width = source.Width / 2;
                if (width == 0)
                {
                    copy.Dispose();
                    return;
                }
                using var half = new Mat(source, new Rect(_camera == Camera.Left ? 0 : width, 0, width, source.Height));
                half.CopyTo(copy);
            }
        }
        catch
        {
            copy.Dispose();
            throw;
        }

        PublishCopy(copy);
    }

    private void QueuePlane(Mat? source)
    {
        var now = Stopwatch.GetTimestamp();
        if (_stopped || now - _lastTick < Stopwatch.Frequency / 30 || source == null || source.Empty())
            return;
        _lastTick = now;

        var copy = Interlocked.Exchange(ref _spare, null) ?? new Mat();
        try
        {
            source.CopyTo(copy);
        }
        catch
        {
            copy.Dispose();
            throw;
        }

        PublishCopy(copy);
    }

    private void PublishCopy(Mat copy)
    {
        // A nonempty slot already has a callback queued. Only the owner returned by
        // Exchange may write to or dispose a Mat, even when the UI is shutting down.
        var previous = Interlocked.Exchange(ref _pending, copy);
        if (previous != null)
            Recycle(previous);
        if (_stopped)
            Interlocked.Exchange(ref _pending, null)?.Dispose();
        else if (previous == null)
            _post(_showLatest);
    }

    private void ShowLatest()
    {
        var frame = Interlocked.Exchange(ref _pending, null);
        if (frame == null) return;
        try
        {
            if (!_stopped) _present(frame);
        }
        finally
        {
            Recycle(frame);
        }
    }

    private void Recycle(Mat frame)
    {
        Interlocked.Exchange(ref _spare, frame)?.Dispose();
        if (_stopped)
            Interlocked.Exchange(ref _spare, null)?.Dispose();
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _unsubscribe();
        Interlocked.Exchange(ref _pending, null)?.Dispose();
        Interlocked.Exchange(ref _spare, null)?.Dispose();
    }
}
