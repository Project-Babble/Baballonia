using Avalonia.Threading;
using Baballonia.Services.events;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.VideoSources;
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
        TryBoostPriority(_eyeThread);
        TryBoostPriority(_faceThread);
        _eyeThread.Start();
        _faceThread.Start();
    }

    private static void TryBoostPriority(Thread thread)
    {
        try
        {
            thread.Priority = ThreadPriority.AboveNormal;
        }
        catch
        {
            // Some restricted platforms disallow raising thread priority.
        }
    }

    private static bool HasPendingFrame(IVideoSource source) => source switch
    {
        SingleCameraSource single => single.HasPendingFrame,
        DualCameraSource dual => dual.HasPendingFrame,
        _ => false
    };

    private const int CoalesceMissThreshold = 3;
    private const int CoalesceBackoffFrames = 60;

    private void Run(DefaultProcessingPipeline pipeline, Action stop, Action<Exception> report)
    {
        var eye = ReferenceEquals(pipeline, _eye);
        int failures = 0;
        int coalesceMisses = 0;
        int coalesceSkipRemaining = 0;
        IVideoSource? source = null;
        int sourceVersion = -1;
        WaitHandle[] signals = [];
        WaitHandle[]? previous = null;
        WaitHandle[] waitSet = [];
        WaitHandle[] coalesceWithLeft = [];
        WaitHandle[] coalesceWithRight = [];
        bool refreshSource = true;

        while (!_stopping)
        {
            float[]? result;
            try
            {
                if (refreshSource || sourceVersion != pipeline.SourceVersion)
                {
                    lock (pipeline.SyncRoot)
                    {
                        source = pipeline.VideoSource;
                        sourceVersion = pipeline.SourceVersion;
                        signals = source?.GetFrameWaitHandles() ?? [];
                    }

                    if (signals.Length > 0)
                    {
                        if (!ReferenceEquals(previous, signals))
                        {
                            waitSet = [pipeline.SourceChanged, .. signals];
                            previous = signals;
                            coalesceMisses = 0;
                            coalesceSkipRemaining = 0;
                            if (signals.Length == 2)
                            {
                                coalesceWithRight = [pipeline.SourceChanged, signals[1]];
                                coalesceWithLeft = [pipeline.SourceChanged, signals[0]];
                            }
                            else
                            {
                                coalesceWithRight = [];
                                coalesceWithLeft = [];
                            }
                        }
                    }
                    else
                    {
                        previous = null;
                        waitSet = [];
                        coalesceWithRight = [];
                        coalesceWithLeft = [];
                        coalesceMisses = 0;
                        coalesceSkipRemaining = 0;
                    }

                    refreshSource = false;
                }

                // SourceChanged also wakes an idle worker on resume, shutdown and camera swaps.
                if (_paused || source == null)
                {
                    if (source == null) failures = 0;
                    pipeline.SourceChanged.WaitOne();
                    refreshSource = true;
                    continue;
                }

                if (signals.Length == 0)
                {
                    // Preserve support for third-party sources without a frame notification.
                    if (pipeline.SourceChanged.WaitOne(10))
                    {
                        refreshSource = true;
                        continue;
                    }
                    // Re-read on next iteration in case the source begins supplying wait handles.
                    refreshSource = true;
                }
                else if (!HasPendingFrame(source))
                {
                    int woken;
                    try
                    {
                        woken = WaitHandle.WaitAny(waitSet);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Detachment or an unplug can close the borrowed handle before WaitAny.
                        // Re-read the set, backing off if the source still reports a closed handle.
                        refreshSource = true;
                        pipeline.SourceChanged.WaitOne(10);
                        continue;
                    }

                    if (woken == 0)
                    {
                        refreshSource = true;
                        continue;
                    }

                    // Adaptively coalesce closely aligned dual-eye cameras into a single inference pass.
                    // Avoids adding 1-2 ms of dead latency per frame when eye cameras run out of phase.
                    if (source is DualCameraSource { HasTwoLiveFeeds: true } dual &&
                        signals.Length == 2 && (woken == 1 || woken == 2))
                    {
                        var peerReady = woken == 1 ? dual.HasPendingRight : dual.HasPendingLeft;
                        if (peerReady)
                        {
                            coalesceMisses = 0;
                            coalesceSkipRemaining = 0;
                        }
                        else if (coalesceSkipRemaining > 0)
                        {
                            coalesceSkipRemaining--;
                        }
                        else
                        {
                            var coalesceSet = woken == 1 ? coalesceWithRight : coalesceWithLeft;
                            var otherSignal = coalesceSet[1];
                            try
                            {
                                if (otherSignal is ManualResetEvent)
                                {
                                    var waitResult = WaitHandle.WaitAny(coalesceSet, 1);
                                    if (waitResult == 0)
                                    {
                                        refreshSource = true;
                                        continue;
                                    }

                                    if (waitResult == 1)
                                    {
                                        coalesceMisses = 0;
                                    }
                                    else if (++coalesceMisses >= CoalesceMissThreshold)
                                    {
                                        // After 3 consecutive timeouts, disable the 1 ms wait for 60 frames,
                                        // then probe once in case camera phase drifted into alignment.
                                        coalesceMisses = CoalesceMissThreshold - 1;
                                        coalesceSkipRemaining = CoalesceBackoffFrames;
                                    }
                                }
                            }
                            catch (ObjectDisposedException)
                            {
                                refreshSource = true;
                                continue;
                            }
                        }
                    }
                }

                lock (pipeline.SyncRoot)
                {
                    if (_stopping || _paused || !ReferenceEquals(source, pipeline.VideoSource))
                    {
                        refreshSource = true;
                        continue;
                    }
                    result = pipeline.RunUpdate();
                }
                failures = 0;
            }
            catch (Exception ex)
            {
                if (_stopping) return;
                refreshSource = true;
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
