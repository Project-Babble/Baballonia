using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.Models;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OscCore;

namespace Baballonia.Tests.Services;

[TestClass]
public sealed class CalibrationRoundTripTests
{
    [TestMethod]
    public void LearnedBoundsSurviveRestartAndManualResetsOnlyChangeOneSide()
    {
        var folder = Directory.CreateTempSubdirectory();
        var options = Options.Create(new LocalSettingsOptions { LocalSettingsFile = Path.Combine(folder.FullName, "settings.json") });
        LocalSettingsService Open() => new(options, NullLogger<LocalSettingsService>.Instance);
        try
        {
            var names = ParameterSenderService.FaceExpressionMap.Keys.ToArray();
            var lower = names.Select((_, i) => 0.01f * i).ToArray();
            var upper = names.Select((_, i) => 0.51f + 0.01f * i).ToArray();
            var first = Open();
            first.SaveSetting("AppSettings_AutoCalibrationEnabled", true);
            using (var service = new CalibrationService(first))
            {
                service.ResetAutoCalibration();
                service.UpdateAutoCalibration(new(lower, [0, 0, 0.1f, 0, 0, 0.9f]));
                service.UpdateAutoCalibration(new(upper, [0, 0, 0.8f, 0, 0, 0.2f]));
            }
            first.ForceSave();

            var second = Open();
            using (var service = new CalibrationService(second))
            {
                Assert.IsTrue(service.AutoCalibrationEnabled);
                for (int i = 0; i < names.Length; i++)
                {
                    Assert.AreEqual(lower[i], service.GetExpressionSetting(names[i] + "Lower"));
                    Assert.AreEqual(upper[i], service.GetExpressionSetting(names[i] + "Upper"));
                }
                Assert.AreEqual(0.1f, service.GetExpressionSetting("LeftEyeLidLower"));
                Assert.AreEqual(0.9f, service.GetExpressionSetting("RightEyeLidUpper"));
                service.AutoCalibrationEnabled = false;
                second.SaveSetting("AppSettings_AutoCalibrationEnabled", false);
                service.ResetMinimums();
                Assert.AreEqual(0f, service.GetExpressionSetting("RightEyeLidLower"));
                Assert.AreEqual(0.9f, service.GetExpressionSetting("RightEyeLidUpper"));
                service.SetExpression("JawOpenLower", 0.25f);
                service.ResetMaximums();
            }
            second.ForceSave();

            using var manual = new CalibrationService(Open());
            Assert.IsFalse(manual.AutoCalibrationEnabled);
            manual.UpdateAutoCalibration(new(lower, null));
            Assert.AreEqual(0.25f, manual.GetExpressionSetting("JawOpenLower"));
            Assert.AreEqual(1f, manual.GetExpressionSetting("JawOpenUpper"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class Eyes() : EyeProcessingPipeline(new EyePipelineEventBus())
    {
        public override float[] RunUpdate() => [-0.5f, 0.25f, 0f, -0.25f, -0.75f, 1f];
    }

    private sealed class Face() : FaceProcessingPipeline(new FacePipelineEventBus())
    {
        public override float[] RunUpdate() => [0f, 1f];
    }

    private static IVideoSource Source(WaitHandle signal)
    {
        var source = new Mock<IVideoSource>();
        source.Setup(s => s.GetFrameWaitHandles()).Returns(new[] { signal });
        return source.Object;
    }

    [TestMethod]
    public async Task CalibratedLidsAndFaceSaturateAtSliderBoundsWithoutClippingSignedGaze()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var target = new Mock<IOscTarget>().SetupAllProperties().Object;
        target.DestinationAddress = IPAddress.Loopback.ToString();
        target.OutPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        var logger = NullLogger<OscSendService>.Instance;
        using var module = new VrcftModuleSendService(logger, target);
        using var dfr = new DfrSendService(logger, target);
        using var vrchat = new VrchatSendService(logger, target);
        var native = new Mock<INativeVrcftService>();
        native.SetupGet(n => n.IsSupported).Returns(true);
        var settings = new Mock<ILocalSettingsService>();
        settings.Setup(s => s.ReadSetting<OutputMode?>(OutputModeSettings.ModeKey, null, false))
            .Returns(OutputMode.BundledVrcft);
        using var calibration = new CalibrationService(settings.Object);
        foreach (var name in new[] { "LeftEyeLid", "RightEyeLid", "CheekPuffLeft", "CheekPuffRight" })
        {
            calibration.SetExpression(name + "Lower", 0.4f);
            calibration.SetExpression(name + "Upper", 0.6f);
        }

        using var eyeSignal = new AutoResetEvent(false);
        using var faceSignal = new AutoResetEvent(false);
        using var eyes = new Eyes { VideoSource = Source(eyeSignal) };
        using var face = new Face { VideoSource = Source(faceSignal) };
        using var loop = new ProcessingLoopService(NullLogger<ProcessingLoopService>.Instance,
            eyes, face, new FacePipelineEventBus(), new EyePipelineEventBus(), null!, null!);
        using var sender = new ParameterSenderService(module, dfr, vrchat, native.Object,
            settings.Object, calibration, loop, NullLogger<ParameterSenderService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sender.StartAsync(timeout.Token);
        try
        {
            async Task Check(string address, float value)
            {
                var received = await receiver.ReceiveAsync(timeout.Token);
                CollectionAssert.AreEqual(new OscMessage(address, value).ToByteArray(), received.Buffer);
            }

            eyeSignal.Set();
            await Check("/LeftEyeX", -0.5f);
            await Check("/LeftEyeY", 0.25f);
            await Check("/LeftEyeLid", 0f);
            await Check("/RightEyeX", -0.25f);
            await Check("/RightEyeY", -0.75f);
            await Check("/RightEyeLid", 1f);
            native.Verify(n => n.SetExpression("LeftEyeLid", 0f), Times.Once);
            native.Verify(n => n.SetExpression("RightEyeLid", 1f), Times.Once);

            faceSignal.Set();
            await Check("/cheekPuffLeft", 0f);
            await Check("/cheekPuffRight", 1f);
        }
        finally
        {
            await sender.StopAsync(CancellationToken.None);
        }
    }
}
