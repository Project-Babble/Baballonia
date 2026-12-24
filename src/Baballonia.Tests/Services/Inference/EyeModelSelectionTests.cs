using System;
using System.IO;
using System.Threading.Tasks;
using Baballonia.Contracts;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class EyeModelSelectionTests
{
    private const string Setting = "EyeHome_EyeModel";

    private static EyePipelineManager Manager(EyeProcessingPipeline pipeline, ILocalSettingsService settings)
    {
        var factory = new InferenceFactory(NullLogger<InferenceFactory>.Instance, settings, NullLoggerFactory.Instance);
        return new EyePipelineManager(NullLogger<EyePipelineManager>.Instance, pipeline, settings, factory, null!);
    }

    [TestMethod]
    public async Task WrongAndUnreadableSelectionsLeaveLiveSessionAndSavedPathUntouched()
    {
        using var pipeline = new EyeProcessingPipeline(new EyePipelineEventBus());
        var settings = new Mock<ILocalSettingsService>();
        var manager = Manager(pipeline, settings.Object);
        var eye = Path.Combine(AppContext.BaseDirectory, "eyeModel.onnx");
        await manager.SelectModelAsync(eye);
        var previous = pipeline.InferenceService;
        Assert.IsNotNull(previous);
        settings.Verify(s => s.SaveSetting(Setting, eye, false), Times.Once);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            manager.SelectModelAsync(Path.Combine(AppContext.BaseDirectory, "faceModel.onnx")));
        var corrupt = Path.GetTempFileName();
        try
        {
            File.WriteAllText(corrupt, "Incomplete model");
            await Assert.ThrowsAsync<OnnxRuntimeException>(() => manager.SelectModelAsync(corrupt));
        }
        finally
        {
            File.Delete(corrupt);
        }

        settings.Verify(s => s.SaveSetting(Setting, It.IsAny<string>(), false), Times.Once);
        Assert.AreSame(previous, pipeline.InferenceService);
        Assert.AreEqual(Utils.EyeRawExpressions, previous.Run()!.Length);
    }

    [TestMethod]
    public async Task TrainerOutputKeepsEachEyesGazeAndLidBeforeFiltering()
    {
        using var pipeline = new EyeProcessingPipeline(new EyePipelineEventBus());
        var manager = Manager(pipeline, Mock.Of<ILocalSettingsService>());
        // A Constant node returns 0..11 with the trainer's blendshape_names metadata.
        await manager.SelectModelAsync(Path.Combine(AppContext.BaseDirectory, "OverlayTests", "eye-channel-indices.onnx"));
        CollectionAssert.AreEqual(new float[] { 0, 1, 2, 6, 7, 8 }, pipeline.InferenceService!.Run());
    }

    [TestMethod]
    public async Task IncompatibleSavedModelRecoversWithBundledEyes()
    {
        using var pipeline = new EyeProcessingPipeline(new EyePipelineEventBus());
        var settings = new Mock<ILocalSettingsService>();
        settings.Setup(s => s.ReadSetting<string>(Setting, "eyeModel.onnx", false)).Returns("faceModel.onnx");
        await Manager(pipeline, settings.Object).LoadInferenceAsync();
        Assert.IsNotNull(pipeline.InferenceService);
        Assert.AreEqual(8, pipeline.InferenceService.GetInputTensor().Dimensions[1]);
        Assert.AreEqual(Utils.EyeRawExpressions, pipeline.InferenceService.Run()!.Length);
    }
}
