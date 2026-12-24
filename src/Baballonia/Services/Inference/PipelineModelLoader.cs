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
