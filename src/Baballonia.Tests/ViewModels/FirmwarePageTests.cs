using System;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.Models;
using Baballonia.Services;
using Baballonia.ViewModels.SplitViewPane;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Baballonia.Tests.ViewModels;

[TestClass]
public class FirmwarePageTests
{
    private const string WhoAmI = """
        {"results":[{"command":"get_who_am_i","result":{"status":"success","data":{"who_am_i":"babble","version":"0.2.0"}}}]}
        """;

    private static FirmwareViewModel Page(ICommandSender sender)
    {
        var ports = new Mock<ICommandSenderFactory>(MockBehavior.Strict);
        ports.Setup(x => x.Create(CommandSenderType.Serial, "COM5")).Returns(sender);
        return new FirmwareViewModel(new FirmwareSessionFactory(NullLoggerFactory.Instance, ports.Object),
            new FirmwareService(NullLogger<FirmwareService>.Instance, ports.Object),
            NullLogger<FirmwareViewModel>.Instance) { SelectedSerialPort = "COM5" };
    }

    [TestMethod]
    public void LegacyHeartbeatsCannotKeepAnUnansweredCommandOpen()
    {
        var reads = 0;
        var sender = new Mock<ICommandSender>();
        sender.Setup(s => s.ReadLine(It.IsAny<TimeSpan>())).Returns(() =>
        {
            if (++reads > 25) Assert.Fail("Each heartbeat restarted the command timeout.");
            return """{"heartbeat":"babble","serial":"123"}""";
        });
        using var session = new FirmwareSessionV1(sender.Object, NullLogger.Instance);
        var result = session.SendCommand(new FirmwareRequests.SetPausedRequest(true), TimeSpan.FromMilliseconds(150));
        Assert.IsFalse(result.IsSuccess);
        Assert.IsNotNull(session.WaitForHeartbeat(TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public async Task NavigatingAwayFromV2ClosesPortWithoutLegacyPauseCommand()
    {
        var sender = new Mock<ICommandSender>();
        sender.Setup(s => s.ReadLine(It.IsAny<TimeSpan>())).Returns(WhoAmI);
        using var page = Page(sender.Object);
        await page.SelectSerialPortCommand.ExecuteAsync(null);
        Assert.IsTrue(page.IsValidDeviceSelected);
        page.SelectedSerialPort = "COM6";
        Assert.IsFalse(page.IsValidDeviceSelected);
        page.Dispose();
        sender.Verify(s => s.WriteLine(It.IsAny<string>()), Times.Once);
        sender.Verify(s => s.Dispose(), Times.Once);
    }

    [TestMethod]
    public async Task LeavingDuringDiscoveryReleasesLateConnection()
    {
        using var gate = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new Mock<ICommandSender>();
        sender.Setup(s => s.ReadLine(It.IsAny<TimeSpan>())).Returns(() =>
        {
            started.TrySetResult();
            if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return WhoAmI;
        });
        using var page = Page(sender.Object);
        var opening = page.SelectSerialPortCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        page.Dispose();
        gate.Set();
        await opening;
        sender.Verify(s => s.Dispose(), Times.Once);
        Assert.IsFalse(page.IsValidDeviceSelected);
    }
}
