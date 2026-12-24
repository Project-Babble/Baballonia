using Baballonia.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Tests.Services;

[TestClass]
public sealed class LatestExpressionsTests
{
    [TestMethod]
    public async Task SlowSenderKeepsLatestOfEachStreamWithoutQueuingOldFrames()
    {
        var pending = new LatestExpressions();
        pending.Publish(new([1f], [2f]));
        for (var i = 0; i < 1000; ++i)
            pending.Publish(new(null, [i]));

        var next = await pending.ReadAsync(0, CancellationToken.None);
        Assert.AreEqual(1f, next!.Value.FaceExpression![0]);
        Assert.AreEqual(999f, next.Value.EyeExpression![0]);
        Assert.IsNull(await pending.ReadAsync(0, CancellationToken.None));
    }

    [TestMethod]
    public async Task IndependentWritersWakeWaitingSenderAndDeliverBothFinalFrames()
    {
        var pending = new LatestExpressions();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = pending.ReadAsync(Timeout.Infinite, timeout.Token);
        Assert.IsFalse(read.IsCompleted);
        var face = Task.Run(() =>
        {
            for (var i = 1; i <= 1000; ++i)
                pending.Publish(new([i], null));
        });
        var eyes = Task.Run(() =>
        {
            for (var i = 1; i <= 1500; ++i)
                pending.Publish(new(null, [i]));
        });

        float lastFace = 0, lastEye = 0;
        while (true)
        {
            var sample = (await read)!.Value;
            if (sample.FaceExpression is { } f)
            {
                Assert.IsTrue(f[0] > lastFace);
                lastFace = f[0];
            }
            if (sample.EyeExpression is { } e)
            {
                Assert.IsTrue(e[0] > lastEye);
                lastEye = e[0];
            }
            if (lastFace == 1000 && lastEye == 1500)
                break;
            read = pending.ReadAsync(Timeout.Infinite, timeout.Token);
        }

        await Task.WhenAll(face, eyes);
        Assert.IsNull(await pending.ReadAsync(0, CancellationToken.None));
    }

    [TestMethod]
    public async Task IdleSenderCanCancelAndEmptyUpdatesDoNotWakeIt()
    {
        var pending = new LatestExpressions();
        using var cancellation = new CancellationTokenSource();
        var read = pending.ReadAsync(Timeout.Infinite, cancellation.Token).AsTask();
        pending.Publish(default);
        Assert.IsFalse(read.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await read);
    }
}
