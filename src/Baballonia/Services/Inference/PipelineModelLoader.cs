using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services.Inference;

// One per pipeline. Camera opens share the first load. Explicit model changes
// supersede an in-flight load and leave the previous session usable until ready.
internal sealed class PipelineModelLoader(
    DefaultProcessingPipeline pipeline, Func<IInferenceRunner> create, ILogger logger) : IDisposable
{
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private int _version;
    private int _selection;
    private bool _disposed;
    private int _activeLoads;
    private Task _pending = Task.CompletedTask;

    public Task EnsureLoadedAsync()
    {
        lock (pipeline.SyncRoot)
        {
            if (_disposed || pipeline.IsDisposed || pipeline.InferenceService != null) return Task.CompletedTask;
            if (!_pending.IsCompleted) return _pending;
            var version = ++_version;
            _activeLoads++;
            return _pending = Task.Run(async () =>
            {
                try { await LoadAsync(version).ConfigureAwait(false); }
                catch (Exception ex) { logger.LogError(ex, "Failed to initialize tracking model"); }
            });
        }
    }

    public Task ReloadAsync(bool onlyIfStarted = false)
    {
        lock (pipeline.SyncRoot)
        {
            if (_disposed || pipeline.IsDisposed || (onlyIfStarted && pipeline.InferenceService == null && _pending.IsCompleted))
                return Task.CompletedTask;
            var version = ++_version;
            _activeLoads++;
            return _pending = Task.Run(() => LoadAsync(version));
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
                    if (_disposed || pipeline.IsDisposed || selection != _selection)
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

    private async Task LoadAsync(int version)
    {
        var entered = false;
        try
        {
            await _loadGate.WaitAsync().ConfigureAwait(false);
            entered = true;

            lock (pipeline.SyncRoot)
            {
                if (_disposed || pipeline.IsDisposed || version != _version)
                    return;
            }

            IInferenceRunner? retired = create();
            lock (pipeline.SyncRoot)
            {
                if (!_disposed && !pipeline.IsDisposed && version == _version)
                    (pipeline.InferenceService, retired) = (retired, pipeline.InferenceService);
            }
            (retired as IDisposable)?.Dispose();
        }
        finally
        {
            if (entered)
                _loadGate.Release();

            bool disposeGate;
            lock (pipeline.SyncRoot)
            {
                _activeLoads--;
                disposeGate = _disposed && _activeLoads == 0;
            }
            if (disposeGate)
                _loadGate.Dispose();
        }
    }

    public void Dispose()
    {
        bool disposeGate;
        lock (pipeline.SyncRoot)
        {
            if (_disposed) return;
            _disposed = true;
            disposeGate = _activeLoads == 0;
        }
        if (disposeGate)
            _loadGate.Dispose();
    }
}
