using System.Collections.Generic;
using Baballonia.VFTCapture.Linux;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests;

[TestClass]
public class LinuxTrackerPowerTests
{
    [TestMethod]
    public void LateShutdownLeavesReplacementRunning()
    {
        var power = new LinuxTrackerPower();
        var commands = new List<bool>();
        power.BeginCapture("/dev/video0", commands.Add);
        power.BeginCapture("/dev/video0", commands.Add);
        power.EndCapture("/dev/video0", commands.Add);
        CollectionAssert.AreEqual(new[] { true, true }, commands);

        power.EndCapture("/dev/video0", commands.Add);
        CollectionAssert.AreEqual(new[] { true, true, false }, commands);
    }

    [TestMethod]
    public void ClosingOneDeviceStillPowersItOffWhenAnotherIsActive()
    {
        var power = new LinuxTrackerPower();
        var first = new List<bool>();
        var second = new List<bool>();
        power.BeginCapture("/dev/video0", first.Add);
        power.BeginCapture("/dev/video2", second.Add);
        power.EndCapture("/dev/video0", first.Add);

        CollectionAssert.AreEqual(new[] { true, false }, first);
        CollectionAssert.AreEqual(new[] { true }, second);
        power.EndCapture("/dev/video2", second.Add);
    }
}
