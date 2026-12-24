using Avalonia.Threading;
using Baballonia.Services.events;
using Baballonia.Services.Inference;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;

namespace Baballonia.Services;

public class ProcessingLoopService : IDisposable
{
    public record struct Expressions(float[]? FaceExpression, float[]? EyeExpression);

    /// <summary>
    /// Called synchronously on the corresponding camera worker. Eye and face notifications can run
    /// concurrently. Each result is a per-frame snapshot. Subscribers must treat arrays as read-only.
    /// </summary>
    public event Action<Expressions>? ExpressionChangeEvent;

    private readonly ILogger<ProcessingLoopService> _logger;
    private readonly FaceProcessingPipeline _face;
    private readonly EyeProcessingPipeline _eye;
    private readonly Thread _eyeThread;
    private readonly Thread _faceThread;
    private readonly object _lifecycle = new();
    private volatile bool _paused;
    private volatile bool _stopping;

    public ProcessingLoopService(
        ILogger<ProcessingLoopService> logger,
        EyeProcessingPipeline eyeProcessingPipeline, FaceProcessingPipeline faceProcessingPipeline,
        IFacePipelineEventBus facePipelineEventBus, IEyePipelineEventBus eyePipelineEventBus,
        FacePipelineManager facePipelineManager, EyePipelineManager eyePipelineManager)
    {
        _logger = logger;
        _eye = eyeProcessingPipeline;
        _face = faceProcessingPipeline;

        _eyeThread = new Thread(() => Run(_eye, () => eyePipelineManager.StopAllCameras(),
            ex => eyePipelineEventBus.Publish(new EyePipelineEvents.ExceptionEvent(ex))))
            { IsBackground = true, Name = "EyeInference" };
        _faceThread = new Thread(() => Run(_face, () => facePipelineManager.StopCamera(),
            ex => facePipelineEventBus.Publish(new FacePipelineEvents.ExceptionEvent(ex))))
            { IsBackground = true, Name = "FaceInference" };
        _eyeThread.Start();
        _faceThread.Start();
    }

    private void Run(DefaultProcessingPipeline pipeline, Action stop, Action<Exception> report)
    {
        var eye = ReferenceEquals(pipeline, _eye);
        int failures = 0;
        WaitHandle[]? previous = null;
        WaitHandle[] waitSet = [];

        while (!_stopping)
        {
            float[]? result;
            try
            {
                IVideoSource? source;
                WaitHandle[] signals;
                lock (pipeline.SyncRoot)
                {
                    source = pipeline.VideoSource;
                    signals = source?.GetFrameWaitHandles() ?? [];
                }

                // SourceChanged also wakes an idle worker on resume, shutdown and camera swaps.
                if (_paused || source == null)
                {
                    if (source == null) failures = 0;
                    pipeline.SourceChanged.WaitOne();
                    continue;
                }

                if (signals.Length == 0)
                {
                    // Preserve support for third-party sources without a frame notification.
                    if (pipeline.SourceChanged.WaitOne(10)) continue;
                }
                else
                {
                    if (!ReferenceEquals(previous, signals))
                    {
                        waitSet = [pipeline.SourceChanged, .. signals];
                        previous = signals;
                    }

                    try
                    {
                        if (WaitHandle.WaitAny(waitSet) == 0) continue;
                    }
                    catch (ObjectDisposedException)
                    {
                        // Detachment or an unplug can close the borrowed handle before WaitAny.
                        // Re-read the set, backing off if the source still reports a closed handle.
                        pipeline.SourceChanged.WaitOne(10);
                        continue;
                    }
                }

                lock (pipeline.SyncRoot)
                {
                    if (_stopping || _paused || !ReferenceEquals(source, pipeline.VideoSource)) continue;
                    result = pipeline.RunUpdate();
                }
                failures = 0;
            }
            catch (Exception ex)
            {
                if (_stopping) return;
                _logger.LogError(ex, "{Worker} failed on {Count} consecutive frames", Thread.CurrentThread.Name, ++failures);
                if (failures <= 3) continue;
                failures = 0;
                try
                {
                    stop();
                }
                catch (Exception stopError)
                {
                    _logger.LogError(stopError, "Could not shut down the failed camera");
                }
                Dispatcher.UIThread.Post(() => report(ex));
                continue;
            }

            if (result == null || _stopping || _paused) continue;
            var expressions = eye ? new Expressions(null, result) : new Expressions(result, null);
            // Keep OSC and calibration outside the pipeline lock. A consumer failure should never
            // disconnect a camera or prevent the other consumers from seeing a valid frame.
            foreach (var handler in Delegate.EnumerateInvocationList(ExpressionChangeEvent))
            {
                try
                {
                    handler(expressions);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to deliver tracking results to {Handler}", handler.Method.Name);
                }
            }
        }
    }

    public void Start() => SetPaused(false);

    public void Pause() => SetPaused(true);

    private void SetPaused(bool paused)
    {
        lock (_lifecycle)
        {
            if (_stopping) return;
            _paused = paused;
            WakeWorkers();
        }
    }

    private void WakeWorkers()
    {
        _eye.SourceChanged.Set();
        _face.SourceChanged.Set();
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_stopping) return;
            _stopping = true;
            WakeWorkers();
        }
        // DI owns the pipelines and disposes their cameras and models after both workers exit.
        if (Thread.CurrentThread != _eyeThread) _eyeThread.Join();
        if (Thread.CurrentThread != _faceThread) _faceThread.Join();
    }
}
