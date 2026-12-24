using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.SDK;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.Platforms;
using Baballonia.ViewModels.SplitViewPane;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public sealed class CameraRoutingTests
{
    private sealed class TestCapture(string address) : Capture(address, NullLogger.Instance)
    {
        public override Task<bool> StartCapture()
        {
            IsReady = true;
            SetRawMat(new Mat(2, 2, MatType.CV_8UC1, Scalar.All(45)));
            return Task.FromResult(true);
        }

        public override Task<bool> StopCapture() => Task.FromResult(true);
    }

    private sealed class Provider(string name, Func<string, bool> matches) : ICaptureFactory
    {
        public string OpenedAddress { get; private set; } = "";
        public string GetProviderName() => name;
        public bool CanConnect(string address) => matches(address);
        public Capture Create(string address) => new TestCapture(OpenedAddress = address);
    }

    private static Provider[] Providers()
    {
        static bool VideoNode(string address) => address.StartsWith("/dev/video", StringComparison.Ordinal);
        static bool Local(string address) => VideoNode(address) || int.TryParse(address, out _);
        static bool Http(string address) => address.StartsWith("http://", StringComparison.Ordinal);
        return
        [
            new("Vive Facial Tracker", Local),
            new("Normal Camera", address => Local(address) || Http(address)),
            new("V4L2 Camera", VideoNode),
            new("Wireless/IP Camera", Http)
        ];
    }

    private static IDeviceEnumerator Devices(Dictionary<string, string> cameras) =>
        Mock.Of<IDeviceEnumerator>(devices => devices.Cameras == cameras);

    [TestMethod]
    [DataRow("OpenIrisTracker", "1", "", "Normal Camera")]
    [DataRow("USB Camera (video2)", "/dev/video2", "", "V4L2 Camera")]
    [DataRow("HTC Multimedia Camera", "3", "", "Vive Facial Tracker")]
    [DataRow("HTC_Multimedia_Camera (video3)", "/dev/video3", "", "Vive Facial Tracker")]
    [DataRow("VIVE Facial Tracker", "1", "", "Vive Facial Tracker")]
    [DataRow("USB Camera", "0", "Vive Facial Tracker", "Vive Facial Tracker")]
    [DataRow("HTC Multimedia Camera", "3", "Normal Camera", "Normal Camera")]
    [DataRow("http://camera/stream", "http://camera/stream", "", "Wireless/IP Camera")]
    public async Task OpensResolvedDeviceWithExpectedBackendInEitherModuleOrder(
        string label, string address, string preferred, string expected)
    {
        var devices = Devices(new() { [label] = address });
        foreach (var providers in new[] { Providers(), Providers().Reverse().ToArray() })
        {
            var connector = new Mock<IPlatformConnector>();
            connector.Setup(c => c.GetCaptureFactories()).Returns(providers);
            var factory = new SingleCameraSourceFactory(NullLogger<SingleCameraSourceFactory>.Instance,
                NullLoggerFactory.Instance, devices, connector.Object);
            using var source = await factory.CreateStart(label, preferred);
            Assert.IsNotNull(source);
            Assert.AreEqual(address, providers.Single(p => p.GetProviderName() == expected).OpenedAddress);
        }
    }

    [TestMethod]
    public void SavedLabelWithChangedCaseMustHaveExactlyOneMatch()
    {
        var cameras = new Dictionary<string, string> { ["OpenIrisTracker"] = "0" };
        var devices = Devices(cameras);
        Assert.AreEqual("0", SingleCameraSourceFactory.ResolveAddress(devices, "openiristracker"));
        cameras["OpenIRISTracker"] = "1";
        Assert.AreEqual("openiristracker", SingleCameraSourceFactory.ResolveAddress(devices, "openiristracker"));
        Assert.AreEqual("1", SingleCameraSourceFactory.ResolveAddress(devices, "OpenIRISTracker"));
    }

    [TestMethod]
    public void PickerUsesResolvedAddressesAndPreservesOverridesOnlyForTheSameCamera()
    {
        const string label = "USB Camera (video2)";
        var cameras = new Dictionary<string, string> { [label] = "/dev/video2", ["Second"] = "/dev/video5" };
        var connector = new Mock<IPlatformConnector>();
        connector.Setup(c => c.GetCaptureFactories()).Returns(Providers());
        var settings = new Mock<ILocalSettingsService>();
        settings.Setup(s => s.ReadSetting<string>("LastOpenedFaceCamera", null, false)).Returns(label);
        settings.Setup(s => s.ReadSetting<string>("LastOpenedPreferredCaptureFaceCamera", null, false))
            .Returns("Vive Facial Tracker");
        var model = new HomePageViewModel.CameraControllerModel(settings.Object, connector.Object,
            Devices(cameras), "FaceCamera", cameras.Keys.ToArray(), Camera.Face, new FacePipelineEventBus());

        Assert.IsTrue(model.CaptureMethodVisible);
        Assert.IsTrue(model.CaptureMethods.Contains("V4L2 Camera"));
        Assert.AreEqual("Vive Facial Tracker", model.SelectedCaptureMethod);
        model.UpdateCameraDropDown(cameras.Keys.ToArray());
        Assert.AreEqual("Vive Facial Tracker", model.SelectedCaptureMethod);

        cameras.Remove(label);
        model.UpdateCameraDropDown(cameras.Keys.ToArray());
        Assert.IsFalse(model.CaptureMethodVisible);
        cameras[label] = "/dev/video2";
        model.UpdateCameraDropDown(cameras.Keys.ToArray());
        Assert.IsTrue(model.CaptureMethodVisible);
        Assert.AreEqual("Vive Facial Tracker", model.SelectedCaptureMethod);
        settings.Verify(s => s.SaveSetting("LastOpenedPreferredCaptureFaceCamera", It.IsAny<string>(), false),
            Times.Never);

        model.DisplayAddress = "Second";
        Assert.AreEqual(Baballonia.Assets.Resources.Home_Backend_Default, model.SelectedCaptureMethod);
    }
}
