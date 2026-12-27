using Baballonia.Contracts;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Filters;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Baballonia.Services;

public sealed record EyeModelOption(string DisplayName, string Path, bool IsDefault)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// This class should be the only place where direct Pipeline modifications happen
/// </summary>
public class EyePipelineManager
{
    public const string DefaultEyeModelName = "eyeModel.onnx";
    public const string DefaultEyeModelDisplayName = "Generic Default (eyeModel.onnx)";
    private const string EyeModelSettingKey = "EyeHome_EyeModel";

    private readonly ILogger<EyePipelineManager> _logger;
    private readonly EyeProcessingPipeline _pipeline;
    private readonly ILocalSettingsService _localSettings;
    private readonly InferenceFactory _inferenceFactory;
    private readonly PipelineModelLoader _model;
    private readonly SingleCameraSourceFactory _singleCameraSourceFactory;

    private string? _currentLeftAddress;
    private string? _currentRightAddress;
    private string _activeEyeModelPath = DefaultEyeModelName;

    public string ActiveEyeModelPath => _activeEyeModelPath;
    public event Action<string>? EyeModelChanged;

    public EyePipelineManager(ILogger<EyePipelineManager> logger, EyeProcessingPipeline pipeline,
        ILocalSettingsService localSettings, InferenceFactory inferenceFactory,
        SingleCameraSourceFactory singleCameraSourceFactory)
    {
        _logger = logger;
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
        var dualTransformer = new DualImageTransformer();
        dualTransformer.LeftTransformer.TargetSize = new Size(128, 128);
        dualTransformer.RightTransformer.TargetSize = new Size(128, 128);
        _pipeline.ImageTransformer = dualTransformer;

        LoadFilter();
        LoadEyeStabilization();
    }

    public Task LoadInferenceAsync() => _model.ReloadAsync();

    public Task SelectModelAsync(string modelPath) =>
        SelectModelAsync(modelPath, persistToModelsDirectory: false);

    public async Task<string> SelectModelAndPersistAsync(string modelPath)
    {
        var savedPath = modelPath;
        await _model.SelectAsync(
            () => _inferenceFactory.Create(modelPath, isEyeModel: true),
            () =>
            {
                savedPath = CopyToPersistentModelsIfNeeded(modelPath, Utils.ModelsDirectory, AppContext.BaseDirectory);
                _localSettings.SaveSetting(EyeModelSettingKey, savedPath);
                _activeEyeModelPath = savedPath;
            });
        EyeModelChanged?.Invoke(savedPath);
        return savedPath;
    }

    public async Task SelectModelAsync(string modelPath, bool persistToModelsDirectory)
    {
        if (persistToModelsDirectory)
        {
            await SelectModelAndPersistAsync(modelPath);
            return;
        }

        await _model.SelectAsync(
            () => _inferenceFactory.Create(modelPath, isEyeModel: true),
            () =>
            {
                _localSettings.SaveSetting(EyeModelSettingKey, modelPath);
                _activeEyeModelPath = modelPath;
            });
        EyeModelChanged?.Invoke(modelPath);
    }

    public async Task SelectDefaultModelAsync()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, DefaultEyeModelName);
        await _model.SelectAsync(
            () => _inferenceFactory.Create(bundled, isEyeModel: true),
            () =>
            {
                _localSettings.SaveSetting(EyeModelSettingKey, DefaultEyeModelName);
                _activeEyeModelPath = DefaultEyeModelName;
            });
        EyeModelChanged?.Invoke(DefaultEyeModelName);
    }

    public static bool IsDefaultModelPath(string? modelPath, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            return true;

        var trimmed = modelPath.Trim();
        if (string.Equals(trimmed, DefaultEyeModelName, StringComparison.OrdinalIgnoreCase))
            return true;

        var bundled = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, DefaultEyeModelName);
        return string.Equals(trimmed, bundled, StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<EyeModelOption> GetAvailableEyeModels(string? modelsDirectory = null)
    {
        var list = new List<EyeModelOption>
        {
            new(DefaultEyeModelDisplayName, DefaultEyeModelName, true)
        };

        var dir = modelsDirectory ?? Utils.ModelsDirectory;
        if (!Directory.Exists(dir))
            return list;

        try
        {
            var models = Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .Where(info => !string.Equals(info.Name, DefaultEyeModelName, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(info.Name, "faceModel.onnx", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(info => info.LastWriteTimeUtc);

            foreach (var info in models)
                list.Add(new EyeModelOption(info.Name, info.FullName, false));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not enumerate saved eye models in {0}: {1}", dir, ex.Message);
        }

        return list;
    }

    public static void MigrateLegacyCalibrationFiles() =>
        MigrateLegacyCalibrationFiles(AppContext.BaseDirectory, Utils.ModelsDirectory, Utils.ModelDataDirectory);

    internal static void MigrateLegacyCalibrationFiles(string baseDirectory, string modelsDirectory, string modelDataDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(baseDirectory) || !Directory.Exists(baseDirectory))
                return;

            var fullBase = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullModels = Path.GetFullPath(modelsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullModelData = Path.GetFullPath(modelDataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!string.Equals(fullBase, fullModels, StringComparison.OrdinalIgnoreCase))
            {
                string[] modelSearchDirs = [fullBase, Path.Combine(fullBase, "Models")];
                foreach (var dir in modelSearchDirs)
                {
                    if (!Directory.Exists(dir) || string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullModels, StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (var file in Directory.EnumerateFiles(dir, "tuned_temporal_eye_tracking*.onnx", SearchOption.TopDirectoryOnly))
                    {
                        Directory.CreateDirectory(fullModels);
                        var dest = Path.Combine(fullModels, Path.GetFileName(file));
                        if (!File.Exists(dest))
                            File.Copy(file, dest, overwrite: false);
                    }
                }
            }

            if (!string.Equals(fullBase, fullModelData, StringComparison.OrdinalIgnoreCase))
            {
                string[] dataSearchDirs = [fullBase, Path.Combine(fullBase, "ModelData")];
                string[] captureFiles = ["gaze.bin", "blink.bin", "user_cal.bin"];
                foreach (var dir in dataSearchDirs)
                {
                    if (!Directory.Exists(dir) || string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullModelData, StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (var name in captureFiles)
                    {
                        var src = Path.Combine(dir, name);
                        if (!File.Exists(src))
                            continue;

                        Directory.CreateDirectory(fullModelData);
                        var dest = Path.Combine(fullModelData, name);
                        if (!File.Exists(dest))
                            File.Copy(src, dest, overwrite: false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Legacy calibration migration encountered an error: {0}", ex.Message);
        }
    }

    internal static string CopyToPersistentModelsIfNeeded(string modelPath, string modelsDirectory, string baseDirectory)
    {
        if (IsDefaultModelPath(modelPath, baseDirectory))
            return DefaultEyeModelName;

        if (!File.Exists(modelPath))
            return modelPath;

        var fullSource = Path.GetFullPath(modelPath);
        var fullModels = Path.GetFullPath(modelsDirectory);
        var modelsPrefix = fullModels.EndsWith(Path.DirectorySeparatorChar)
            ? fullModels
            : fullModels + Path.DirectorySeparatorChar;

        if (fullSource.StartsWith(modelsPrefix, StringComparison.OrdinalIgnoreCase))
            return fullSource;

        try
        {
            Directory.CreateDirectory(fullModels);
            var fileName = Path.GetFileName(fullSource);
            var dest = Path.Combine(fullModels, fileName);

            if (File.Exists(dest))
            {
                if (FilesHaveIdenticalContent(fullSource, dest))
                    return dest;

                var stem = Path.GetFileNameWithoutExtension(fileName);
                var ext = Path.GetExtension(fileName);
                dest = Path.Combine(fullModels, $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
                var suffix = 2;
                while (File.Exists(dest))
                {
                    dest = Path.Combine(fullModels, $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}_{suffix++}{ext}");
                }
            }

            File.Copy(fullSource, dest, overwrite: false);
            return dest;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not copy eye model {0} to persistent directory {1}: {2}", modelPath, modelsDirectory, ex.Message);
            return modelPath;
        }
    }

    private static bool FilesHaveIdenticalContent(string firstPath, string secondPath)
    {
        var firstInfo = new FileInfo(firstPath);
        var secondInfo = new FileInfo(secondPath);
        if (firstInfo.Length != secondInfo.Length)
            return false;

        using var firstStream = File.OpenRead(firstPath);
        using var secondStream = File.OpenRead(secondPath);
        var firstHash = SHA256.HashData(firstStream);
        var secondHash = SHA256.HashData(secondStream);
        return firstHash.AsSpan().SequenceEqual(secondHash);
    }

    internal static string? ResolveEyeModelPath(
        string? saved,
        string modelsDirectory,
        string baseDirectory,
        out bool recoveredToPersistent)
    {
        recoveredToPersistent = false;
        if (IsDefaultModelPath(saved, baseDirectory))
            return null;

        var raw = saved!.Trim();
        var unescaped = raw.Contains('%') ? Uri.UnescapeDataString(raw) : raw;

        if (Path.IsPathRooted(raw) && File.Exists(raw))
        {
            if (IsCustomModelInInstallDir(raw, modelsDirectory, baseDirectory))
            {
                var migrated = CopyToPersistentModelsIfNeeded(raw, modelsDirectory, baseDirectory);
                recoveredToPersistent = !string.Equals(migrated, raw, StringComparison.Ordinal);
                return migrated;
            }
            return raw;
        }

        if (!string.Equals(unescaped, raw, StringComparison.Ordinal) && Path.IsPathRooted(unescaped) && File.Exists(unescaped))
        {
            recoveredToPersistent = true;
            return IsCustomModelInInstallDir(unescaped, modelsDirectory, baseDirectory)
                ? CopyToPersistentModelsIfNeeded(unescaped, modelsDirectory, baseDirectory)
                : unescaped;
        }

        // Recover calibrated models stored in persistent ModelsDirectory even if the saved path
        // pointed to an older install directory, moved folder, or different drive.
        var fileName = Path.GetFileName(unescaped);
        if (!string.IsNullOrEmpty(fileName) && Directory.Exists(modelsDirectory))
        {
            var persistentCandidate = Path.Combine(modelsDirectory, fileName);
            if (File.Exists(persistentCandidate))
            {
                recoveredToPersistent = !string.Equals(persistentCandidate, raw, StringComparison.Ordinal);
                return persistentCandidate;
            }
        }

        var baseCandidate = Path.Combine(baseDirectory, raw);
        if (File.Exists(baseCandidate))
        {
            if (IsCustomModelInInstallDir(baseCandidate, modelsDirectory, baseDirectory))
            {
                var migrated = CopyToPersistentModelsIfNeeded(baseCandidate, modelsDirectory, baseDirectory);
                recoveredToPersistent = !string.Equals(migrated, raw, StringComparison.Ordinal);
                return migrated;
            }
            return baseCandidate;
        }

        if (!string.Equals(unescaped, raw, StringComparison.Ordinal))
        {
            var unescapedBaseCandidate = Path.Combine(baseDirectory, unescaped);
            if (File.Exists(unescapedBaseCandidate))
            {
                if (IsCustomModelInInstallDir(unescapedBaseCandidate, modelsDirectory, baseDirectory))
                {
                    var migrated = CopyToPersistentModelsIfNeeded(unescapedBaseCandidate, modelsDirectory, baseDirectory);
                    recoveredToPersistent = true;
                    return migrated;
                }
                return unescapedBaseCandidate;
            }
        }

        return baseCandidate;
    }

    private static bool IsCustomModelInInstallDir(string candidatePath, string modelsDirectory, string baseDirectory)
    {
        var fullCandidate = Path.GetFullPath(candidatePath);
        var fullBase = Path.GetFullPath(baseDirectory);
        var fullModels = Path.GetFullPath(modelsDirectory);
        if (string.Equals(fullBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            fullModels.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase))
            return false;

        var basePrefix = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;
        if (!fullCandidate.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var name = Path.GetFileName(fullCandidate);
        return name.StartsWith("tuned_temporal_eye_tracking", StringComparison.OrdinalIgnoreCase);
    }

    internal Task ReloadIfStartedAsync() => _model.ReloadAsync(onlyIfStarted: true);

    public void LoadInference() => LoadInferenceAsync().GetAwaiter().GetResult();

    private DefaultInferenceRunner CreateInference()
    {
        var saved = _localSettings.ReadSetting<string>(EyeModelSettingKey, DefaultEyeModelName);
        var bundled = Path.Combine(AppContext.BaseDirectory, DefaultEyeModelName);
        var resolved = ResolveEyeModelPath(saved, Utils.ModelsDirectory, AppContext.BaseDirectory, out var recoveredToPersistent);
        if (!string.IsNullOrEmpty(resolved))
        {
            try
            {
                var runner = _inferenceFactory.Create(resolved, isEyeModel: true);
                _activeEyeModelPath = resolved;
                if (recoveredToPersistent)
                    _localSettings.SaveSetting(EyeModelSettingKey, resolved);
                return runner;
            }
            catch (Exception ex)
            {
                // Previous releases saved the path before trying to load it. Keep
                // the preference for removable drives and use a working session now.
                _logger.LogWarning(ex, "Could not load saved eye model {Model}. Using bundled model", saved);
            }
        }

        _activeEyeModelPath = DefaultEyeModelName;
        return _inferenceFactory.Create(bundled, isEyeModel: true);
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
        _pipeline.StabilizeEyes = stabilizeEyes;
    }

    public void SetLeftTransformation(CameraSettings cameraSettings)
    {
        if (_pipeline.ImageTransformer is DualImageTransformer dual)
            dual.LeftTransformer.Transformation = cameraSettings;
    }
    public void SetRightTransformation(CameraSettings cameraSettings)
    {
        if (_pipeline.ImageTransformer is DualImageTransformer dual)
            dual.RightTransformer.Transformation = cameraSettings;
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
        _ = _model.EnsureLoadedAsync();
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
