using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.Platforms;
using Baballonia.ViewModels.SplitViewPane;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Baballonia.Tests.ViewModels;

[TestClass]
public sealed class HomeCalibrationTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly Mock<IVROverlay> Overlay = new();
        private readonly FaceProcessingPipeline _face;
        private readonly EyeProcessingPipeline _eyes;
        public readonly HomePageViewModel Page;

        public Fixture()
        {
            var settings = Mock.Of<ILocalSettingsService>();
            var devices = new Mock<IDeviceEnumerator>();
            devices.Setup(d => d.UpdateCameras()).Returns(new Dictionary<string, string>());
            var face = new FacePipelineEventBus();
            var eyes = new EyePipelineEventBus();
            _face = new FaceProcessingPipeline(face);
            _eyes = new EyeProcessingPipeline(eyes);
            Page = new HomePageViewModel(
                new FacePipelineManager(NullLogger<FacePipelineManager>.Instance, _face, settings, null!, null!),
                new EyePipelineManager(NullLogger<EyePipelineManager>.Instance, _eyes, settings, null!, null!),
                face, eyes, Overlay.Object, devices.Object, settings, NullLogger<HomePageViewModel>.Instance,
                new DropOverlayService(), Mock.Of<IPlatformConnector>());
        }

        public void Dispose()
        {
            Page.Dispose();
            _face.Dispose();
            _eyes.Dispose();
        }
    }

    [TestMethod]
    public void SwitchingCamerasCannotCropTheNewFeedToTheOldPreview()
    {
        using var test = new Fixture();
        foreach (var camera in new[] { test.Page.LeftCamera, test.Page.RightCamera, test.Page.FaceCamera })
        {
            camera.IsCameraRunning = true;
            camera.CropManager.MaxSize = new CameraSize { Width = 320, Height = 240 };
            camera.IsCameraRunning = false;
            camera.SelectWholeFrame();
            Assert.AreEqual(new RegionOfInterest(0, 0, 0, 0), camera.CameraSettings.Roi);
        }
    }

    [TestMethod]
    public async Task FailedFileChooserReleasesCalibrationCommandAndAllowsRetry()
    {
        using var test = new Fixture();
        var provider = new Mock<IStorageProvider>();
        var picker = new TaskCompletionSource<IReadOnlyList<IStorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SetupSequence(p => p.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()))
            .Returns(picker.Task)
            .ReturnsAsync(Array.Empty<IStorageFile>());

        var choosing = test.Page.ChooseEyeModelAsync(provider.Object);
        Assert.IsFalse(test.Page.RequestVRCalibrationCommand.CanExecute(null));
        picker.SetException(new IOException("Unable to select a suitable storage provider"));
        var result = await choosing;
        Assert.IsTrue(result is { success: false });
        Assert.IsTrue(test.Page.RequestVRCalibrationCommand.CanExecute(null));
        Assert.IsNull(await test.Page.ChooseEyeModelAsync(provider.Object));
        provider.Verify(p => p.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()), Times.Exactly(2));
    }

    [TestMethod]
    [DataRow(CalibrationRoutine.Routines.BasicCalibration)]
    [DataRow(CalibrationRoutine.Routines.FaceMouthCapture)]
    public async Task LeavingHomeBeforeOverlayStopsDoesNotUpdateUnloadedControls(CalibrationRoutine.Routines routine)
    {
        using var test = new Fixture();
        var finish = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Overlay.Setup(o => o.EyeTrackingCalibrationRequested(routine)).Returns(finish.Task);
        test.Page.RequestedVRCalibration = routine;
        var running = test.Page.RequestVRCalibrationCommand.ExecuteAsync(null);
        test.Page.Dispose();
        finish.SetResult((false, "Overlay closed"));
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        test.Overlay.Verify(o => o.EyeTrackingCalibrationRequested(routine), Times.Once);
    }
}
