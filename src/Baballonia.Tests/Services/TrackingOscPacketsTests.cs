using System;
using System.Linq;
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

    [TestMethod]
    public void VrcFaceTrackingPayloadMapsDerivedMouthAndEyeBrowKeysToOfficialIndices()
    {
        const int payloadOffset = 28;
        var payload = new VrcFaceTrackingPayload();
        var faceNames = ParameterSenderService.FaceExpressionMap.Keys.ToList();

        // Indexed face dispatch (used on ParameterSenderService hot path)
        payload.SetFace(faceNames.IndexOf("NoseSneerLeft"), 0.40f);
        payload.SetFace(faceNames.IndexOf("NoseSneerRight"), 0.50f);
        payload.SetFace(faceNames.IndexOf("MouthShrugLower"), 0.60f);
        payload.SetFace(faceNames.IndexOf("MouthSmileLeft"), 0.70f);
        payload.SetFace(faceNames.IndexOf("MouthSmileRight"), 0.80f);

        // Eye widen / squint / brow expressions
        payload.SetEyeExpression("LeftEyeSquint", 0.20f);
        payload.SetEyeExpression("RightEyeSquint", 0.25f);
        payload.SetEyeExpression("LeftEyeWiden", 0.30f);
        payload.SetEyeExpression("RightEyeWiden", 0.35f);
        payload.SetEyeExpression("LeftEyeBrow", 0.45f);
        payload.SetEyeExpression("RightEyeBrow", 0.55f);

        var packet = payload.BuildPacket().ToArray();
        static byte Expected(float v) => (byte)(Math.Clamp(v, 0f, 1f) * 255);

        Assert.AreEqual(Expected(0.25f), packet[payloadOffset + 14]); // EyeSquintRight
        Assert.AreEqual(Expected(0.20f), packet[payloadOffset + 15]); // EyeSquintLeft
        Assert.AreEqual(Expected(0.35f), packet[payloadOffset + 16]); // EyeWideRight
        Assert.AreEqual(Expected(0.30f), packet[payloadOffset + 17]); // EyeWideLeft
        Assert.AreEqual(Expected(0.55f), packet[payloadOffset + 18]); // BrowPinchRight
        Assert.AreEqual(Expected(0.45f), packet[payloadOffset + 19]); // BrowPinchLeft
        Assert.AreEqual(Expected(0.55f), packet[payloadOffset + 20]); // BrowLowererRight
        Assert.AreEqual(Expected(0.45f), packet[payloadOffset + 21]); // BrowLowererLeft
        Assert.AreEqual(Expected(0.35f), packet[payloadOffset + 22]); // BrowInnerUpRight
        Assert.AreEqual(Expected(0.30f), packet[payloadOffset + 23]); // BrowInnerUpLeft
        Assert.AreEqual(Expected(0.35f), packet[payloadOffset + 24]); // BrowOuterUpRight
        Assert.AreEqual(Expected(0.30f), packet[payloadOffset + 25]); // BrowOuterUpLeft

        Assert.AreEqual(Expected(0.60f), packet[payloadOffset + 42]); // JawMandibleRaise
        Assert.AreEqual(Expected(0.50f), packet[payloadOffset + 60]); // MouthUpperDeepenRight
        Assert.AreEqual(Expected(0.40f), packet[payloadOffset + 61]); // MouthUpperDeepenLeft
        Assert.AreEqual(Expected(0.50f), packet[payloadOffset + 62]); // NoseSneerRight
        Assert.AreEqual(Expected(0.40f), packet[payloadOffset + 63]); // NoseSneerLeft
        Assert.AreEqual(Expected(0.80f), packet[payloadOffset + 70]); // MouthCornerPullRight
        Assert.AreEqual(Expected(0.70f), packet[payloadOffset + 71]); // MouthCornerPullLeft
        Assert.AreEqual(Expected(0.80f), packet[payloadOffset + 72]); // MouthCornerSlantRight
        Assert.AreEqual(Expected(0.70f), packet[payloadOffset + 73]); // MouthCornerSlantLeft
        Assert.AreEqual(Expected(0.60f), packet[payloadOffset + 81]); // MouthRaiserLower

        // ClearEyes zeroes eye & brow keys (0..25) without clearing face keys.
        payload.ClearEyes();
        packet = payload.BuildPacket().ToArray();
        for (int k = 0; k < 26; k++)
            Assert.AreEqual(0, packet[payloadOffset + k], $"Eye/brow key {k} should be cleared");
        Assert.AreEqual(Expected(0.60f), packet[payloadOffset + 42]);
        Assert.AreEqual(Expected(0.80f), packet[payloadOffset + 72]);
    }
}
