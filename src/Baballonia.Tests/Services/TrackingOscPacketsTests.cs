using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OscCore;

namespace Baballonia.Tests.Services;

[TestClass]
public sealed class TrackingOscPacketsTests
{
    [TestMethod]
    [DataRow("/avatar/parameters/")]
    [DataRow("/avatar ")]
    [DataRow("foobar")]
    public void InvalidSavedPrefixKeepsBothChannelSetsUsable(string invalid)
    {
        Assert.IsFalse(TrackingOscPackets.IsValidPrefix(invalid));
        foreach (var previous in new string[] { null, "/avatar/parameters" })
        {
            var prefix = TrackingOscPackets.ResolvePrefix(invalid, previous);
            Assert.AreEqual(previous ?? "", prefix);
            foreach (var map in new[] { ParameterSenderService.EyeExpressionMap, ParameterSenderService.FaceExpressionMap })
            {
                var channels = TrackingOscPackets.CreateChannels(map, prefix);
                Assert.AreEqual(map.Count, channels.Length);
                foreach (var (name, packet) in channels)
                    CollectionAssert.AreEqual(new OscMessage(prefix + map[name], 0f).ToByteArray(), packet);
            }
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/avatar/parameters")]
    public void ValidPrefixReplacesPreviousRoute(string prefix)
    {
        Assert.IsTrue(TrackingOscPackets.IsValidPrefix(prefix));
        Assert.AreEqual(prefix, TrackingOscPackets.ResolvePrefix(prefix, "/old"));
    }

    [TestMethod]
    public void ReusedChannelsMatchOscCoreForEveryAddressAndPrefix()
    {
        foreach (var map in new[] { ParameterSenderService.EyeExpressionMap, ParameterSenderService.FaceExpressionMap })
        foreach (var prefix in new[] { "", "/avatar/parameters" })
        {
            var channels = TrackingOscPackets.CreateChannels(map, prefix);
            Assert.AreEqual(map.Count, channels.Length);
            int index = 0;
            foreach (var (name, address) in map)
            {
                var channel = channels[index++];
                Assert.AreEqual(name, channel.Name);
                foreach (float value in new[] { 0.75f, -0.125f, 0f })
                {
                    TrackingOscPackets.SetValue(channel.Packet, value);
                    CollectionAssert.AreEqual(new OscMessage(prefix + address, value).ToByteArray(), channel.Packet);
                }
            }
        }
    }

    [TestMethod]
    public void ReusedNativeEyePacketsPreserveAxisOrderSignAndCalibratedClosure()
    {
        var packets = TrackingOscPackets.CreateNativeEyes();
        TrackingOscPackets.SetNativeEyes(packets, [0.5f, -0.25f, 0f, -1f, 1f, 0f], 0.5f, 1f);
        CollectionAssert.AreEqual(new OscMessage("/tracking/eye/EyesClosedAmount", 0.25f).ToByteArray(), packets[0]);
        CollectionAssert.AreEqual(new OscMessage("/tracking/eye/LeftRightPitchYaw",
            11.25f, -45f, -45f, 22.5f).ToByteArray(), packets[1]);

        TrackingOscPackets.SetNativeEyes(packets, [-1f, 1f, 0f, 1f, -1f, 0f], 1.25f, 1f);
        CollectionAssert.AreEqual(new OscMessage("/tracking/eye/EyesClosedAmount", 0f).ToByteArray(), packets[0]);
        CollectionAssert.AreEqual(new OscMessage("/tracking/eye/LeftRightPitchYaw",
            -45f, 45f, 45f, -45f).ToByteArray(), packets[1]);
    }

    [TestMethod]
    public async Task PartialBatchSendsOnlyCurrentPacketsAndCanBeReusedAfterAwait()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var target = new Mock<IOscTarget>().SetupAllProperties().Object;
        target.DestinationAddress = IPAddress.Loopback.ToString();
        target.OutPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        using var sender = new VrcftModuleSendService(NullLogger<OscSendService>.Instance, target);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sent = 0;
        sender.OnMessagesDispatched += count => sent += count;
        var packets = TrackingOscPackets.CreateNativeEyes();
        await sender.SendPackets(packets, timeout.Token);
        TrackingOscPackets.SetValue(packets[0], 0.5f);
        await sender.SendPackets(new(packets, 0, 1), timeout.Token);
        Assert.AreEqual(3, sent);
        CollectionAssert.AreEqual(new OscMessage("/tracking/eye/EyesClosedAmount", 0f).ToByteArray(),
            (await receiver.ReceiveAsync(timeout.Token)).Buffer);
        CollectionAssert.AreEqual(packets[1], (await receiver.ReceiveAsync(timeout.Token)).Buffer);
        CollectionAssert.AreEqual(packets[0], (await receiver.ReceiveAsync(timeout.Token)).Buffer);
    }
}
