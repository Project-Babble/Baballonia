using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Baballonia.Contracts;
using Baballonia.Services.Calibration;

namespace Baballonia.Services;

public class CalibrationService : ICalibrationService, IDisposable
{
    private const float AutoCalSeed = 0.5f;

    // Expression parameter names
    private readonly Dictionary<string, string> _eyeExpressionMap = new()
    {
        { "LeftEyeX", "/LeftEyeX" },
        { "LeftEyeY", "/LeftEyeY" },
        { "RightEyeX", "/RightEyeX" },
        { "RightEyeY", "/RightEyeY" },
    };

    private readonly Dictionary<string, string> _faceExpressionMap = new()
    {
        { "LeftEyeLid", "/LeftEyeLid" },
        { "LeftEyeWiden", "/LeftEyeWiden" },
        // { "LeftEyeLower", "/LeftEyeLower" },
        { "LeftEyeBrow", "/LeftEyeBrow" },
        { "RightEyeX", "/RightEyeX" },
        { "RightEyeY", "/RightEyeY" },
        { "RightEyeLid", "/RightEyeLid" },
        { "RightEyeWiden", "/RightEyeWiden" },
        // { "RightEyeLower", "/RightEyeLower" },
        { "RightEyeBrow", "/RightEyeBrow" },
        { "CheekPuffLeft", "/cheekPuffLeft" },
        { "CheekPuffRight", "/cheekPuffRight" },
        { "CheekSuckLeft", "/cheekSuckLeft" },
        { "CheekSuckRight", "/cheekSuckRight" },
        { "JawOpen", "/jawOpen" },
        { "JawForward", "/jawForward" },
        { "JawLeft", "/jawLeft" },
        { "JawRight", "/jawRight" },
        { "NoseSneerLeft", "/noseSneerLeft" },
        { "NoseSneerRight", "/noseSneerRight" },
        { "MouthFunnel", "/mouthFunnel" },
        { "MouthPucker", "/mouthPucker" },
        { "MouthLeft", "/mouthLeft" },
        { "MouthRight", "/mouthRight" },
        { "MouthRollUpper", "/mouthRollUpper" },
        { "MouthRollLower", "/mouthRollLower" },
        { "MouthShrugUpper", "/mouthShrugUpper" },
        { "MouthShrugLower", "/mouthShrugLower" },
        { "MouthClose", "/mouthClose" },
        { "MouthSmileLeft", "/mouthSmileLeft" },
        { "MouthSmileRight", "/mouthSmileRight" },
        { "MouthFrownLeft", "/mouthFrownLeft" },
        { "MouthFrownRight", "/mouthFrownRight" },
        { "MouthDimpleLeft", "/mouthDimpleLeft" },
        { "MouthDimpleRight", "/mouthDimpleRight" },
        { "MouthUpperUpLeft", "/mouthUpperUpLeft" },
        { "MouthUpperUpRight", "/mouthUpperUpRight" },
        { "MouthLowerDownLeft", "/mouthLowerDownLeft" },
        { "MouthLowerDownRight", "/mouthLowerDownRight" },
        { "MouthPressLeft", "/mouthPressLeft" },
        { "MouthPressRight", "/mouthPressRight" },
        { "MouthStretchLeft", "/mouthStretchLeft" },
        { "MouthStretchRight", "/mouthStretchRight" },
        { "TongueOut", "/tongueOut" },
        { "TongueUp", "/tongueUp" },
        { "TongueDown", "/tongueDown" },
        { "TongueLeft", "/tongueLeft" },
        { "TongueRight", "/tongueRight" },
        { "TongueRoll", "/tongueRoll" },
        { "TongueBendDown", "/tongueBendDown" },
        { "TongueCurlUp", "/tongueCurlUp" },
        { "TongueSquish", "/tongueSquish" },
        { "TongueFlat", "/tongueFlat" },
        { "TongueTwistLeft", "/tongueTwistLeft" },
        { "TongueTwistRight", "/tongueTwistRight" }
    };

    private static readonly string[] FaceExpressionNames = ParameterSenderService.FaceExpressionMap.Keys.ToArray();

    // Eye lid expression names and their indices in the eye output array
    private static readonly (string Name, int Index)[] EyeLidExpressions =
    [
        ("LeftEyeLid", 2),
        ("RightEyeLid", 5)
    ];

    private readonly ConcurrentDictionary<string, CalibrationParameter> _expressionSettings = new();

    private readonly ILocalSettingsService _localSettingsService;
    private readonly ProcessingLoopService? _processingLoopService;
    private readonly object _updateGate = new();
    private readonly object _saveGate = new();
    private readonly Timer _saveTimer;
    private bool _dirty;
    private bool _disposed;
    private volatile bool _autoCalibrationEnabled;

    public bool AutoCalibrationEnabled
    {
        get => _autoCalibrationEnabled;
        set
        {
            lock (_updateGate)
            {
                if (_disposed || _autoCalibrationEnabled == value)
                    return;

                _autoCalibrationEnabled = value;
            }

            if (!value)
                FlushPendingSettings();
            AutoCalibrationEnabledChanged?.Invoke(value);
        }
    }

    public event Action? AutoCalibrationReset;
    public event Action<bool>? AutoCalibrationEnabledChanged;

    public CalibrationService(ILocalSettingsService localSettingsService, ProcessingLoopService? processingLoopService = null)
    {
        _localSettingsService = localSettingsService;
        _processingLoopService = processingLoopService;
        _saveTimer = new Timer(_ => FlushPendingSettings());

        // AppSettingsViewModel is only created when its page is opened.
        _autoCalibrationEnabled = _localSettingsService.ReadSetting("AppSettings_AutoCalibrationEnabled", false);
        Load();
        if (_processingLoopService != null)
            _processingLoopService.ExpressionChangeEvent += UpdateAutoCalibration;
    }

    public void UpdateAutoCalibration(ProcessingLoopService.Expressions expressions)
    {
        if (!_autoCalibrationEnabled)
            return;

        lock (_updateGate)
        {
            if (!_autoCalibrationEnabled || _disposed)
                return;

            bool changed = false;
            if (expressions.FaceExpression is { } face)
            {
                for (int i = 0; i < FaceExpressionNames.Length && i < face.Length; i++)
                    changed |= ExpandRange(FaceExpressionNames[i], face[i]);
            }

            if (expressions.EyeExpression is { } eye)
            {
                foreach (var (name, index) in EyeLidExpressions)
                    if (index < eye.Length)
                        changed |= ExpandRange(name, eye[index]);
            }

            // Keep JSON serialization off both inference threads. A steady stream of changes
            // must not keep postponing the save indefinitely.
            if (changed && !_dirty)
            {
                _dirty = true;
                _saveTimer.Change(TimeSpan.FromSeconds(4), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private bool ExpandRange(string name, float sample)
    {
        if (!float.IsFinite(sample) || !_expressionSettings.TryGetValue(name, out var current) ||
            (sample >= current.Lower && sample <= current.Upper))
            return false;

        // Readers in the OSC and UI paths may still hold the previous bounds.
        _expressionSettings[name] = new CalibrationParameter(
            Math.Min(sample, current.Lower), Math.Max(sample, current.Upper), current.Min, current.Max);
        return true;
    }

    public void SetExpression(string expression, float value)
    {
        if (string.IsNullOrEmpty(expression) || !float.IsFinite(value))
            return;

        var isUpper = expression.EndsWith("Upper", StringComparison.Ordinal);
        if (!isUpper && !expression.EndsWith("Lower", StringComparison.Ordinal))
            return;

        var name = expression[..^5];
        lock (_updateGate)
        {
            if (_disposed || !_expressionSettings.TryGetValue(name, out var current))
                return;

            if ((isUpper ? current.Upper : current.Lower) == value)
                return;

            _expressionSettings[name] = new CalibrationParameter(
                isUpper ? current.Lower : value, isUpper ? value : current.Upper, current.Min, current.Max);
            _dirty = true;
        }
        FlushPendingSettings();
    }

    public CalibrationParameter GetExpressionSettings(string parameterName)
    {
        return _expressionSettings.TryGetValue(parameterName, out var settings) ?
            settings :
            new CalibrationParameter();
    }

    public float GetExpressionSetting(string expression)
    {
        if (!expression.EndsWith("Lower") && !expression.EndsWith("Upper")) return 0;

        var isUpper = expression.EndsWith("Upper");
        var parameterName = expression[..^5]; // Remove "Upper"/"Lower", both 5 letters in size :3

        _expressionSettings.TryGetValue(parameterName, out var currentSettings);

        if (currentSettings == null)
            return 0;

        return isUpper ? currentSettings.Upper : currentSettings.Lower;
    }

    public void FlushPendingSettings()
    {
        // Serialize snapshots in order, allowing workers to update ranges while a save runs.
        lock (_saveGate)
        {
            Dictionary<string, CalibrationParameter> snapshot;
            lock (_updateGate)
            {
                if (!_dirty) return;

                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _dirty = false;
                snapshot = new Dictionary<string, CalibrationParameter>(_expressionSettings);
            }
            _localSettingsService.SaveSetting("CalibrationParams", snapshot);
        }
    }

    private void Load()
    {
        var parameters = _localSettingsService.ReadSetting<ConcurrentDictionary<string, CalibrationParameter>?>("CalibrationParams");
        _expressionSettings.Clear();
        if (parameters == null)
        {
            foreach (var parameterName in _eyeExpressionMap)
            {
                _expressionSettings[parameterName.Key] = new CalibrationParameter(-1, 1f, -1f, 1f);
            }

            foreach (var parameterName in _faceExpressionMap)
            {
                _expressionSettings[parameterName.Key] = new CalibrationParameter(0, 1f, 0f, 1f);
            }
        }
        else
        {
            var eyeParameterNames = _eyeExpressionMap.Keys;
            foreach (var parameterName in eyeParameterNames)
            {
                var param = parameters.GetValueOrDefault(parameterName);
                _expressionSettings[parameterName] = param ?? new CalibrationParameter(-1f, 1f, -1f, 1f);
            }
            var faceParameterNames = _faceExpressionMap.Keys;
            foreach (var parameterName in faceParameterNames)
            {
                var param = parameters.GetValueOrDefault(parameterName);
                _expressionSettings[parameterName] = param ?? new CalibrationParameter(0f, 1f, 0f, 1f);
            }
        }
    }

    public void ResetValues() => ResetBounds(lower: true, upper: true);
    public void ResetMinimums() => ResetBounds(lower: true, upper: false);
    public void ResetMaximums() => ResetBounds(lower: false, upper: true);

    private void ResetBounds(bool lower, bool upper)
    {
        lock (_updateGate)
        {
            if (_disposed) return;
            foreach (var (name, current) in _expressionSettings)
            {
                _expressionSettings[name] = new CalibrationParameter(
                    lower ? current.Min : current.Lower, upper ? current.Max : current.Upper, current.Min, current.Max);
            }
            _dirty = true;
        }
        FlushPendingSettings();
    }

    public void ResetAutoCalibration()
    {
        lock (_updateGate)
        {
            if (_disposed) return;
            foreach (var name in FaceExpressionNames)
                SeedRange(name);

            foreach (var (name, _) in EyeLidExpressions)
                SeedRange(name);
            _dirty = true;
        }
        FlushPendingSettings();
        AutoCalibrationReset?.Invoke();
    }

    private void SeedRange(string name)
    {
        if (_expressionSettings.TryGetValue(name, out var current))
            _expressionSettings[name] = new CalibrationParameter(AutoCalSeed, AutoCalSeed, current.Min, current.Max);
    }

    public void Dispose()
    {
        lock (_updateGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (_processingLoopService != null)
            _processingLoopService.ExpressionChangeEvent -= UpdateAutoCalibration;
        FlushPendingSettings();
        _saveTimer.Dispose();
    }
}
