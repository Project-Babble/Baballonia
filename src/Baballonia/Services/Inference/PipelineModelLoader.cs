using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Baballonia.Services.Inference;

// One per pipeline. Camera opens share the first load. Explicit model changes
// supersede an in-flight load and leave the previous session usable until ready.
internal sealed class PipelineModelLoader(
    DefaultProcessingPipeline pipeline, Func<IInferenceRunner> create, ILogger logger)
{
    private int _version;
    private int _selection;
    private Task _pending = Task.CompletedTask;

    public Task EnsureLoadedAsync()
    {
        lock (pipeline.SyncRoot)
        {
            if (pipeline.IsDisposed || pipeline.InferenceService != null) return Task.CompletedTask;
            if (!_pending.IsCompleted) return _pending;
            var version = ++_version;
            return _pending = Task.Run(() =>
            {
                try { Load(version); }
                catch (Exception ex) { logger.LogError(ex, "Failed to initialize tracking model"); }
            });
        }
    }

    public Task ReloadAsync(bool onlyIfStarted = false)
    {
        lock (pipeline.SyncRoot)
        {
            if (pipeline.IsDisposed || (onlyIfStarted && pipeline.InferenceService == null && _pending.IsCompleted))
                return Task.CompletedTask;
            var version = ++_version;
            return _pending = Task.Run(() => Load(version));
        }
    }

    // Prepare a selection independently. A failed pick must not cancel a camera's
    // initial load, which may still be running when the file picker closes.
    public Task SelectAsync(Func<IInferenceRunner> prepare, Action saveSelection)
    {
        int selection;
        lock (pipeline.SyncRoot)
            selection = ++_selection;
        return Task.Run(() =>
        {
            IInferenceRunner? retired = prepare();
            try
            {
                lock (pipeline.SyncRoot)
                {
                    if (pipeline.IsDisposed || selection != _selection)
                        throw new OperationCanceledException("Model selection was superseded.");
                    saveSelection();
                    _version++;
                    (pipeline.InferenceService, retired) = (retired, pipeline.InferenceService);
                }
            }
            finally
            {
                (retired as IDisposable)?.Dispose();
            }
        });
    }

    private void Load(int version)
    {
        IInferenceRunner? retired = create();
        lock (pipeline.SyncRoot)
        {
            if (!pipeline.IsDisposed && version == _version)
                (pipeline.InferenceService, retired) = (retired, pipeline.InferenceService);
        }
        (retired as IDisposable)?.Dispose();
    }
}
