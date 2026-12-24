using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.NativeVrcft;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using VRCFaceTracking.Core.Models;

namespace Baballonia.Tests.Services;

[TestClass]
public class VrcftSettingsAdapterTests
{
    [TestMethod]
    [DataRow(-1, -1, 9001, 9000)] // No saved settings
    [DataRow(0, 0, 9001, 9000)]   // Incomplete settings from a previous startup
    [DataRow(9101, 9100, 9101, 9100)]
    public async Task Load_PreservesPortsAndOnlySavesSubsequentChanges(
        int savedIn, int savedOut, int expectedIn, int expectedOut)
    {
        var stored = new Dictionary<string, JsonElement>
        {
            ["OSCOutPort"] = JsonSerializer.SerializeToElement(8888)
        };
        if (savedIn >= 0)
        {
            stored["VRCFT_OSCInPort"] = JsonSerializer.SerializeToElement(savedIn);
            stored["VRCFT_OSCOutPort"] = JsonSerializer.SerializeToElement(savedOut);
        }

        var settings = new Mock<ILocalSettingsService>(MockBehavior.Strict);
        settings.Setup(s => s.ReadSetting<JsonElement>(It.IsAny<string>(), default, false))
            .Returns((string key, JsonElement missing, bool _) => stored.GetValueOrDefault(key, missing));
        settings.Setup(s => s.SaveSetting(It.IsAny<string>(), It.IsAny<object?>(), false))
            .Callback((string key, object? value, bool _) => stored[key] = JsonSerializer.SerializeToElement(value));

        var adapter = new VrcftSettingsAdapter(settings.Object);
        var target = new OscTarget(adapter);
        await adapter.Load(target);

        Assert.AreEqual(expectedIn, target.InPort);
        Assert.AreEqual(expectedOut, target.OutPort);
        Assert.AreEqual("127.0.0.1", target.DestinationAddress);
        settings.Verify(s => s.SaveSetting(It.IsAny<string>(), It.IsAny<object?>(), false), Times.Never);

        target.OutPort = 9200;
        Assert.AreEqual(9200, stored["VRCFT_OSCOutPort"].GetInt32());
        Assert.AreEqual(8888, stored["OSCOutPort"].GetInt32());
    }
}
