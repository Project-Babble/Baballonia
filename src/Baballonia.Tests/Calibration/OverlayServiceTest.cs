using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Baballonia.Assets;
using Baballonia.Desktop.Calibration;
using Baballonia.Services;
using Baballonia.Services.events;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using OpenCvSharp;
using Routine = Baballonia.Helpers.CalibrationRoutine.Routines;

namespace Baballonia.Tests.Calibration;

[TestClass]
public class OverlayTrainerServiceTest
{
    [TestMethod]
    public async Task SecondLaunchCannotStopActiveRequestAndFailureAllowsRetry()
    {
        var program = new Mock<IOverlayProgram>();
        program.Setup(p => p.CanStart()).Returns(false);
        var eyes = new EyePipelineEventBus();
        using var service = new OverlayTrainerService(NullLogger<OverlayTrainerService>.Instance,
            program.Object, null!, null!, null!, null!, new FacePipelineEventBus(), eyes);
        using var pair = new Mat(8, 8, MatType.CV_8UC2, Scalar.All(70));
        for (var i = 0; i < 2; i++)
        {
            var running = service.EyeTrackingCalibrationRequested(Routine.BasicCalibration);
            var duplicate = await service.EyeTrackingCalibrationRequested(Routine.BasicCalibrationNoTutorial);
            Assert.AreEqual((false, Resources.Aero_Overlay_AlreadyRunning), duplicate);
            eyes.Publish(new EyePipelineEvents.NewTransformedFrameEvent(pair));
            Assert.AreEqual((false, Resources.Aero_Overlay_NotFound), await running);
            Assert.IsFalse(eyes.HasSubscribers<EyePipelineEvents.NewTransformedFrameEvent>());
        }
        program.Verify(p => p.CanStart(), Times.Exactly(2));
        program.Verify(p => p.Stop(), Times.Never);
    }

    [TestMethod]
    public void PartialRoutinesRequireAnExistingRecordingForTheOtherStep()
    {
        using var directory = new TemporaryDirectory();
        bool CanRun(Routine routine) => OverlayTrainerService.HasRequiredSamples(routine, directory.Path);
        Assert.IsTrue(CanRun(Routine.BasicCalibration));
        Assert.IsFalse(CanRun(Routine.BlinkOnly));
        Assert.IsFalse(CanRun(Routine.GazeOnly));
        File.WriteAllBytes(Path.Combine(directory.Path, "gaze.bin"), [1]);
        File.WriteAllBytes(Path.Combine(directory.Path, "blink.bin"), []);
        Assert.IsTrue(CanRun(Routine.BlinkOnly));
        Assert.IsFalse(CanRun(Routine.GazeOnly));
        File.WriteAllBytes(Path.Combine(directory.Path, "blink.bin"), [2]);
        Assert.IsTrue(CanRun(Routine.GazeOnly));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    [TestMethod]
    public async Task CaptureUploadRoundTripsAcrossBufferBoundariesWithoutNetwork()
    {
        using var key = RSA.Create(2048);
        var bytes = RandomNumberGenerator.GetBytes(3 * 65536 + 7);
        using var source = new MemoryStream(bytes);
        using var payload = new MemoryStream();
        var request = await DataUploaderService.PrepareUploadAsync(source, payload, key, "sample.bin");
        Assert.AreSame(payload, request.InputStream);
        Assert.AreEqual(0L, payload.Position);
        Assert.AreEqual(Convert.ToBase64String(SHA256.HashData(payload.ToArray())), request.ChecksumSHA256);
        using var reader = new BinaryReader(payload);
        using var aes = Aes.Create();
        aes.Key = key.Decrypt(reader.ReadBytes(reader.ReadInt32()), RSAEncryptionPadding.OaepSHA256);
        aes.IV = reader.ReadBytes(16);
        using var decrypted = new CryptoStream(payload, aes.CreateDecryptor(), CryptoStreamMode.Read);
        using var original = new MemoryStream();
        await decrypted.CopyToAsync(original);
        CollectionAssert.AreEqual(bytes, original.ToArray());
    }
}
