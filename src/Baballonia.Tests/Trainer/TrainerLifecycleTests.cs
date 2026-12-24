using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Desktop.Calibration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Trainer;

[TestClass]
public class TrainerLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // Emit one real progress line. Holding stdin open lets the test cancel a
    // live subprocess without needing camera data or running the actual trainer.
    private static ProcessStartInfo Trainer(bool holdOpen = false) => new()
    {
        FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
        Arguments = OperatingSystem.IsWindows()
            ? "/d /c echo Batch 1/4, Loss: 0.5" + (holdOpen ? " & set /p wait=" : "")
            : "-c \"echo Batch 1/4, Loss: 0.5" + (holdOpen ? "; read wait" : "") + "\"",
        RedirectStandardOutput = true,
        RedirectStandardInput = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    [TestMethod]
    public async Task FailedLaunchAllowsRetryAndProgressIsDrainedBeforeCompletion()
    {
        using var service = new TrainerService(NullLogger<TrainerService>.Instance);
        var missing = Trainer();
        missing.FileName = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Assert.ThrowsExactly<Win32Exception>(() => service.Start(missing));

        var reports = 0;
        service.OnProgress += _ => reports++;
        service.Start(Trainer());
        await service.WaitAsync().WaitAsync(Timeout);
        Assert.AreEqual(1, reports);
    }

    [TestMethod]
    public async Task ClosingOverlayStopsRunningTrainerAndAllowsImmediateRetry()
    {
        using var service = new TrainerService(NullLogger<TrainerService>.Instance);
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnProgress += _ => started.TrySetResult();
        service.Start(Trainer(holdOpen: true), cancellation.Token);
        var completion = service.WaitAsync();
        await started.Task.WaitAsync(Timeout);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => completion.WaitAsync(Timeout));

        service.Start(Trainer());
        await service.WaitAsync().WaitAsync(Timeout);
    }

    [TestMethod]
    public async Task DisconnectedOverlayFaultsCalibrationTask()
    {
        using var service = new TrainerService(NullLogger<TrainerService>.Instance);
        service.OnProgress += _ => throw new IOException("Overlay closed");
        service.Start(Trainer(holdOpen: true));
        await Assert.ThrowsExactlyAsync<IOException>(() => service.WaitAsync().WaitAsync(Timeout));
    }
}
