using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Desktop.Calibration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Calibration;

[TestClass]
public class OverlayProgramTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // Keep a real child process waiting on stdin without needing a VR runtime.
    private static ProcessStartInfo Overlay() => new()
    {
        FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
        Arguments = OperatingSystem.IsWindows() ? "/d /c set /p wait=" : "-c \"read wait\"",
        RedirectStandardInput = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    [TestMethod]
    public async Task RestartCompletesOnlyThePreviousExitWatch()
    {
        using var launcher = new OverlayProgram(NullLogger<OverlayProgram>.Instance);
        launcher.Start(Overlay());
        var previous = launcher.WaitForExitAsync();
        launcher.Start(Overlay());
        var current = launcher.WaitForExitAsync();
        await previous.WaitAsync(Timeout);
        Assert.IsFalse(current.IsCompleted);

        launcher.Stop();
        await current.WaitAsync(Timeout);
    }

    [TestMethod]
    public async Task CancelledWaitStillAllowsShutdownAndPreventsLateLaunch()
    {
        using var launcher = new OverlayProgram(NullLogger<OverlayProgram>.Instance);
        using var cts = new CancellationTokenSource();
        launcher.Start(Overlay());
        var watch = launcher.WaitForExitAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => watch.WaitAsync(Timeout));
        var exit = launcher.WaitForExitAsync();
        Assert.IsFalse(exit.IsCompleted);
        launcher.Dispose();
        await exit.WaitAsync(Timeout);
        Assert.ThrowsExactly<ObjectDisposedException>(() => launcher.Start(Overlay()));
    }
}
