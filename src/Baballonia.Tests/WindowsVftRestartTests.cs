using Baballonia.VFTCapture.Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests;

[TestClass]
public class WindowsVftRestartTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void LateReaderExitDoesNotPowerOffReplacement(bool secondEnableSucceeds)
    {
        int opens = 0, shutdowns = 0;
        var power = new TrackerPower(() => ++opens == 1 || secondEnableSucceeds, () => shutdowns++);

        power.BeginCapture();
        // Stop has timed out while the first reader is still in a native read.
        power.BeginCapture();
        power.EndCapture();
        Assert.AreEqual(0, shutdowns);
        Assert.AreEqual(2, opens);

        power.EndCapture();
        Assert.AreEqual(1, shutdowns);
    }

    [TestMethod]
    public void SubsequentFailedActivationDoesNotDisableTracker()
    {
        int shutdowns = 0;
        var available = true;
        var power = new TrackerPower(() => available, () => shutdowns++);
        power.BeginCapture();
        power.EndCapture();
        available = false;
        power.BeginCapture();
        power.EndCapture();
        Assert.AreEqual(1, shutdowns);
    }
}
