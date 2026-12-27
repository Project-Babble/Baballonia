using Baballonia.Contracts;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Filters;
using OpenCvSharp;
using System;
using System.Threading;

namespace Baballonia.Services.Inference;

public interface IProcessingPipeline
{
    float[]? RunUpdate();
}

public class DefaultProcessingPipeline : IProcessingPipeline, IDisposable
{
    static DefaultProcessingPipeline()
    {
        try
        {
            // Keep OpenCV single-threaded so small eye/face frames never spin-contend on ConCRT/TBB/GCD pools.
            Cv2.SetNumThreads(1);
        }
        catch
        {
            // Resilient if native OpenCV is unavailable or rejects threading configuration.
        }
    }

    // Workers and pipeline managers synchronize inference, reconfiguration and teardown here.
    internal object SyncRoot { get; } = new();
    internal AutoResetEvent SourceChanged { get; } = new(false);
    internal bool IsDisposed { get; private set; }

    private int _sourceVersion;
    internal int SourceVersion => Volatile.Read(ref _sourceVersion);

    private IVideoSource? _videoSource;
    public IVideoSource? VideoSource
    {
        get => _videoSource;
        set
        {
            _videoSource = value;
            Interlocked.Increment(ref _sourceVersion);
            // A dual source can keep its identity when either camera changes.
            SourceChanged.Set();
        }
    }

    public IImageTransformer? ImageTransformer;
    public IImageConverter? ImageConverter;
    public IInferenceRunner? InferenceService;
    public IFilter? Filter;

    public virtual float[]? RunUpdate()
    {
        using var frame = VideoSource?.GetFrame(ColorType.Gray8);
        if (frame == null)
            return null;

        using var transformed = ImageTransformer?.Apply(frame);
        if (transformed == null || InferenceService == null)
            return null;

        ImageConverter?.Convert(transformed, InferenceService.GetInputTensor());
        return RunInference();
    }

    protected float[]? RunInference()
    {
        var result = InferenceService?.Run();
        if (result == null || Filter == null) return result;
        // Only the default runner guarantees exclusive ownership of each snapshot.
        return InferenceService is DefaultInferenceRunner && Filter is OneEuroFilter filter
            ? filter.FilterOwned(result)
            : Filter.Filter(result);
    }

    public virtual void Dispose()
    {
        lock (SyncRoot)
        {
            if (IsDisposed) return;
            IsDisposed = true;
            _videoSource?.Dispose();
            _videoSource = null;
            SourceChanged.Dispose();
            (InferenceService as IDisposable)?.Dispose();
            InferenceService = null;
            (ImageTransformer as IDisposable)?.Dispose();
            ImageTransformer = null;
            (ImageConverter as IDisposable)?.Dispose();
            ImageConverter = null;
            (Filter as IDisposable)?.Dispose();
            Filter = null;
        }
    }
}
