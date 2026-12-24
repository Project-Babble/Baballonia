using System;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class PipelineModelLoaderTests
{
    [TestMethod]
    public async Task CameraOpensShareOneSessionAndUnusedPipelinesStayCold()
    {
        using var pipeline = new DefaultProcessingPipeline();
        using var gate = new ManualResetEventSlim();
        var count = 0;
        var runner = Mock.Of<IInferenceRunner>();
        var loader = new PipelineModelLoader(pipeline, () =>
        {
            Interlocked.Increment(ref count);
            if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return runner;
        }, NullLogger.Instance);

        await loader.ReloadAsync(onlyIfStarted: true);
        Assert.AreEqual(0, count);
        var first = loader.EnsureLoadedAsync();
        var second = loader.EnsureLoadedAsync();
        gate.Set();
        await Task.WhenAll(first, second);
        await loader.EnsureLoadedAsync();
        Assert.AreEqual(1, count);
        Assert.AreSame(runner, pipeline.InferenceService);
    }

    [TestMethod]
    public async Task StaleSessionIsReleasedWhenReloadOrShutdownWins()
    {
        using var pipeline = new DefaultProcessingPipeline();
        using var gate = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = new Mock<IInferenceRunner>();
        var disposable = old.As<IDisposable>();
        var replacement = Mock.Of<IInferenceRunner>();
        var count = 0;
        var loader = new PipelineModelLoader(pipeline, () =>
        {
            if (Interlocked.Increment(ref count) != 1) return replacement;
            started.SetResult();
            if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return old.Object;
        }, NullLogger.Instance);
        var first = loader.EnsureLoadedAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reload = loader.ReloadAsync(onlyIfStarted: true);
        gate.Set();
        await Task.WhenAll(first, reload);
        Assert.AreSame(replacement, pipeline.InferenceService);
        disposable.Verify(x => x.Dispose(), Times.Once);
        pipeline.Dispose();
        await loader.EnsureLoadedAsync();
        Assert.AreEqual(2, count);
    }
}
