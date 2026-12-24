using Baballonia.Contracts;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Filters;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services;

/// <summary>
/// This class should be the only place where direct Pipeline modifications happen
/// </summary>
public class EyePipelineManager
{
    private readonly ILogger<EyePipelineManager> _logger;
    private readonly EyeProcessingPipeline _pipeline;
    private readonly ILocalSettingsService _localSettings;
    private readonly InferenceFactory _inferenceFactory;
    private readonly SingleCameraSourceFactory _singleCameraSourceFactory;

    private string? _currentLeftAddress;
    private string? _currentRightAddress;

    public EyePipelineManager(ILogger<EyePipelineManager> logger, EyeProcessingPipeline pipeline,
        ILocalSettingsService localSettings, InferenceFactory inferenceFactory,
        SingleCameraSourceFactory singleCameraSourceFactory)
    {
        _logger = logger;
        _pipeline = pipeline;
        _localSettings = localSettings;
        _inferenceFactory = inferenceFactory;
        _singleCameraSourceFactory = singleCameraSourceFactory;

        InitializePipeline();
    }

    private void InitializePipeline()
    {
        _pipeline.ImageConverter = new MatToFloatTensorConverter();
        var dualTransformer = new DualImageTransformer();
        dualTransformer.LeftTransformer.TargetSize = new Size(128, 128);
        dualTransformer.RightTransformer.TargetSize = new Size(128, 128);
        _pipeline.ImageTransformer = dualTransformer;

        _ = LoadInferenceAsync();
        LoadFilter();
        LoadEyeStabilization();
    }

    private int _modelVersion;

    public Task LoadInferenceAsync()
    {
        var version = Interlocked.Increment(ref _modelVersion);
        return Task.Run(() => LoadInference(version));
    }

    public void LoadInference() => LoadInference(Interlocked.Increment(ref _modelVersion));

    private void LoadInference(int version)
    {
        // Loading ONNX can be expensive. Keep processing the previous model until the new one is ready.
        IInferenceRunner? retired = CreateInference();
        lock (_pipeline.SyncRoot)
        {
            if (!_pipeline.IsDisposed && version == Volatile.Read(ref _modelVersion))
            {
                (_pipeline.InferenceService, retired) = (retired, _pipeline.InferenceService);
            }
        }
        (retired as IDisposable)?.Dispose();
    }

    private DefaultInferenceRunner CreateInference()
    {
        const string defaultEyeModelName = "eyeModel.onnx";
        var eyeModelName = _localSettings.ReadSetting<string>("EyeHome_EyeModel", defaultEyeModelName);
        var eyeModelPath = Path.Combine(AppContext.BaseDirectory, eyeModelName);

        if (File.Exists(eyeModelPath)) return _inferenceFactory.Create(eyeModelPath, isEyeModel: true);

        // Older versions saved the picker's URI-escaped path (e.g. "John%20Smith"). Recover those settings.
        if (eyeModelName.Contains('%'))
        {
            var unescapedPath = Path.Combine(AppContext.BaseDirectory, Uri.UnescapeDataString(eyeModelName));
            if (File.Exists(unescapedPath))
            {
                _logger.LogInformation("Recovered URI-escaped eye model path {}", unescapedPath);
                _localSettings.SaveSetting("EyeHome_EyeModel", unescapedPath);
                return _inferenceFactory.Create(unescapedPath, isEyeModel: true);
            }
        }

        _logger.LogError("{} Does not exists, Loading default...", eyeModelPath);

        eyeModelName = defaultEyeModelName;
        eyeModelPath = Path.Combine(AppContext.BaseDirectory, eyeModelName);

        return _inferenceFactory.Create(eyeModelPath, isEyeModel: true);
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

        var eyeArray = new float[Utils.EyeRawExpressions];
        var eyeFilter = new OneEuroFilter(
            eyeArray,
            minCutoff: cutoff,
            beta: speedCutoff
        );

        SetFilter(eyeFilter);
    }

    public void LoadEyeStabilization()
    {
        var stabilizeEyes = _localSettings.ReadSetting<bool>("AppSettings_StabilizeEyes", true);
        lock (_pipeline.SyncRoot)
            _pipeline.StabilizeEyes = stabilizeEyes;
    }

    public void SetLeftTransformation(CameraSettings cameraSettings)
    {
        lock (_pipeline.SyncRoot)
        {
            if (_pipeline.ImageTransformer is DualImageTransformer dual)
                dual.LeftTransformer.Transformation = cameraSettings;
        }
    }
    public void SetRightTransformation(CameraSettings cameraSettings)
    {
        lock (_pipeline.SyncRoot)
        {
            if (_pipeline.ImageTransformer is DualImageTransformer dual)
                dual.RightTransformer.Transformation = cameraSettings;
        }
    }

    private int _leftVersion;
    private int _rightVersion;

    public Task<bool> StartLeftVideoSource(string cameraAddress, string preferredBackend) =>
        StartCamera(cameraAddress, preferredBackend, left: true, onlyIfStopped: false);

    public Task<bool> StartRightVideoSource(string cameraAddress, string preferredBackend) =>
        StartCamera(cameraAddress, preferredBackend, left: false, onlyIfStopped: false);

    public Task<bool> TryStartLeftIfNotRunning(string cameraAddress, string preferredBackend) =>
        StartCamera(cameraAddress, preferredBackend, left: true, onlyIfStopped: true);

    public Task<bool> TryStartRightIfNotRunning(string cameraAddress, string preferredBackend) =>
        StartCamera(cameraAddress, preferredBackend, left: false, onlyIfStopped: true);

    private async Task<bool> StartCamera(string address, string backend, bool left, bool onlyIfStopped)
    {
        int version;
        IVideoSource? previous;
        bool shared;
        lock (_pipeline.SyncRoot)
        {
            if (_pipeline.IsDisposed) return false;
            var current = left ? _currentLeftAddress : _currentRightAddress;
            if (current != null && (onlyIfStopped || current == address)) return true;
            if (string.IsNullOrEmpty(address)) return false;

            previous = DetachCamera(left);
            version = left ? _leftVersion : _rightVersion;
            shared = address == (left ? _currentRightAddress : _currentLeftAddress);
            if (shared)
            {
                // Both eyes use the same physical device. Transfer ownership of its wide frame
                // to the single source instead of opening the same camera twice.
                var dual = (DualCameraSource)_pipeline.VideoSource!;
                _pipeline.VideoSource = left ? dual.RightCam : dual.LeftCam;
                dual.LeftCam = dual.RightCam = null;
                dual.Dispose();
                _currentLeftAddress = _currentRightAddress = address;
            }
        }

        previous?.Dispose();
        if (shared) return true;

        var camera = string.IsNullOrEmpty(backend)
            ? await _singleCameraSourceFactory.CreateStart(address)
            : await _singleCameraSourceFactory.CreateStart(address, backend);
        if (camera == null) return false;

        lock (_pipeline.SyncRoot)
        {
            // Re-read the other eye after opening. It may have changed during the handshake.
            if (!_pipeline.IsDisposed && version == (left ? _leftVersion : _rightVersion))
            {
                var dual = _pipeline.VideoSource as DualCameraSource ?? new DualCameraSource();
                if (left)
                {
                    dual.LeftCam = camera;
                    _currentLeftAddress = address;
                }
                else
                {
                    dual.RightCam = camera;
                    _currentRightAddress = address;
                }

                _pipeline.ResetHistory();
                _pipeline.VideoSource = dual;
                return true;
            }
        }
        camera.Dispose();
        return false;
    }

    // Called under SyncRoot. Dispose detached cameras outside the lock so the other eye can keep running.
    private IVideoSource? DetachCamera(bool left)
    {
        var source = _pipeline.VideoSource;
        if (left) _leftVersion++;
        else _rightVersion++;

        if (source == null) return null;
        _pipeline.ResetHistory();
        if (source is DualCameraSource dual)
        {
            var detached = left ? dual.LeftCam : dual.RightCam;
            if (left)
            {
                _currentLeftAddress = null;
                dual.LeftCam = null;
            }
            else
            {
                _currentRightAddress = null;
                dual.RightCam = null;
            }

            if (dual.LeftCam == null && dual.RightCam == null)
            {
                _pipeline.VideoSource = null;
                dual.Dispose();
            }
            else
            {
                _pipeline.VideoSource = dual;
            }
            return detached;
        }

        _currentLeftAddress = _currentRightAddress = null;
        _pipeline.VideoSource = null;
        return source;
    }

    public void StopLeftCamera() => StopCamera(left: true);
    public void StopRightCamera() => StopCamera(left: false);

    private void StopCamera(bool left)
    {
        IVideoSource? detached;
        lock (_pipeline.SyncRoot)
            detached = DetachCamera(left);
        detached?.Dispose();
    }

    public void StopAllCameras()
    {
        IVideoSource? previous;
        lock (_pipeline.SyncRoot)
        {
            _leftVersion++;
            _rightVersion++;
            _currentRightAddress = _currentLeftAddress = null;
            previous = _pipeline.VideoSource;
            _pipeline.VideoSource = null;
            _pipeline.ResetHistory();
        }
        previous?.Dispose();
    }

    public bool IsUsingSameCamera()
    {
        lock (_pipeline.SyncRoot)
            return _currentLeftAddress == _currentRightAddress && _currentLeftAddress != null;
    }

    public void SetFilter(IFilter? filter)
    {
        lock (_pipeline.SyncRoot)
            _pipeline.Filter = filter;
    }
}
