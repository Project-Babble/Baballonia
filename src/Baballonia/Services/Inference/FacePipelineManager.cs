using Baballonia.Contracts;
using Baballonia.Services.Inference.Filters;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Baballonia.Services.Inference;

/// <summary>
/// This class should be the only place where direct Pipeline modifications happen
/// </summary>
public class FacePipelineManager
{
    private readonly FaceProcessingPipeline _pipeline;
    private readonly ILocalSettingsService _localSettings;
    private readonly InferenceFactory _inferenceFactory;
    private readonly PipelineModelLoader _model;
    private readonly SingleCameraSourceFactory _singleCameraSourceFactory;

    public FacePipelineManager(ILogger<FacePipelineManager> logger, FaceProcessingPipeline pipeline,
        ILocalSettingsService localSettings, InferenceFactory inferenceFactory,
        SingleCameraSourceFactory singleCameraSourceFactory)
    {
        _pipeline = pipeline;
        _localSettings = localSettings;
        _inferenceFactory = inferenceFactory;
        _singleCameraSourceFactory = singleCameraSourceFactory;

        _model = new PipelineModelLoader(pipeline, CreateInference, logger);
        InitializePipeline();
    }

    private void InitializePipeline()
    {
        _pipeline.ImageConverter = new MatToFloatTensorConverter();
        _pipeline.ImageTransformer = new ImageTransformer();

        LoadFilter();
    }

    public Task LoadInferenceAsync() => _model.ReloadAsync();

    internal Task ReloadIfStartedAsync() => _model.ReloadAsync(onlyIfStarted: true);

    public void LoadInference() => LoadInferenceAsync().GetAwaiter().GetResult();

    public DefaultInferenceRunner CreateInference()
    {
        const string defaultFaceModel = "faceModel.onnx";
        return _inferenceFactory.Create(Path.Combine(AppContext.BaseDirectory, defaultFaceModel));
    }

    public void LoadFilter()
    {
        var enabled = _localSettings.ReadSetting<bool>("AppSettings_OneEuroEnabled");
        var cutoff = _localSettings.ReadSetting<float>("AppSettings_OneEuroMinFreqCutoff");
        var speedCutoff = _localSettings.ReadSetting<float>("AppSettings_OneEuroSpeedCutoff");

        if (!enabled)
        {
            SetFilter(null);
            return;
        }

        var faceArray = new float[Utils.FaceRawExpressions];
        var faceFilter = new OneEuroFilter(
            faceArray,
            minCutoff: cutoff,
            beta: speedCutoff
        );

        SetFilter(faceFilter);
    }

    private int _cameraVersion;

    public void StopCamera() => SetVideoSource(null);

    public void SetVideoSource(IVideoSource? videoSource)
    {
        IVideoSource? previous;
        lock (_pipeline.SyncRoot)
        {
            _cameraVersion++;
            previous = _pipeline.VideoSource;
            if (ReferenceEquals(previous, videoSource)) return;
            if (videoSource != null) _ = _model.EnsureLoadedAsync();
            _pipeline.VideoSource = videoSource;
        }
        previous?.Dispose();
    }

    public void SetTransformation(CameraSettings cameraSettings)
    {
        lock (_pipeline.SyncRoot)
        {
            if (_pipeline.ImageTransformer is ImageTransformer transformer)
                transformer.Transformation = cameraSettings;
        }
    }

    public Task<bool> TryStartIfNotRunning(string cameraAddress, string preferredBackend) =>
        StartCamera(cameraAddress, preferredBackend, onlyIfStopped: true);

    public Task<bool> StartVideoSource(string cameraAddress, string preferredBackend) =>
        StartCamera(cameraAddress, preferredBackend, onlyIfStopped: false);

    private async Task<bool> StartCamera(string address, string backend, bool onlyIfStopped)
    {
        int version;
        IVideoSource? previous;
        lock (_pipeline.SyncRoot)
        {
            if (_pipeline.IsDisposed) return false;
            previous = _pipeline.VideoSource;
            if (onlyIfStopped && previous != null) return true;
            if (string.IsNullOrEmpty(address)) return false;
            version = ++_cameraVersion;
            _pipeline.VideoSource = null;
        }

        previous?.Dispose();
        _ = _model.EnsureLoadedAsync();
        var camera = string.IsNullOrEmpty(backend)
            ? await _singleCameraSourceFactory.CreateStart(address)
            : await _singleCameraSourceFactory.CreateStart(address, backend);
        if (camera == null) return false;

        lock (_pipeline.SyncRoot)
        {
            // Stop or another open may have superseded this request during the device handshake.
            if (!_pipeline.IsDisposed && version == _cameraVersion)
            {
                _pipeline.VideoSource = camera;
                return true;
            }
        }
        camera.Dispose();
        return false;
    }

    public void SetFilter(IFilter? filter)
    {
        lock (_pipeline.SyncRoot)
            _pipeline.Filter = filter;
    }

    public static string GenerateMD5(string filepath)
    {
        using var stream = File.OpenRead(filepath);
        using var md5 = MD5.Create();
        var hash = md5.ComputeHash(stream);
        return BitConverter.ToString(hash).Replace("-", "");
    }
}
