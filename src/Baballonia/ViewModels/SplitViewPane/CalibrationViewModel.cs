using Avalonia.Threading;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Models;
using Baballonia.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;

namespace Baballonia.ViewModels.SplitViewPane;

public partial class CalibrationViewModel : ViewModelBase, IDisposable
{
    public ObservableCollection<SliderBindableSetting> EyeSettings { get; set; }
    public ObservableCollection<SliderBindableSetting> JawSettings { get; set; }
    public ObservableCollection<SliderBindableSetting> MouthSettings { get; set; }
    public ObservableCollection<SliderBindableSetting> TongueSettings { get; set; }
    public ObservableCollection<SliderBindableSetting> NoseSettings { get; set; }
    public ObservableCollection<SliderBindableSetting> CheekSettings { get; set; }

    private ILocalSettingsService _settingsService { get; }
    private readonly ICalibrationService _calibrationService;
    private readonly ProcessingLoopService _processingLoopService;
    // Separate latest values prevent a busy face camera from displacing an eye update.
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private float[]? _latestEye;
    private float[]? _latestFace;
    private bool _refreshingBounds;
    private bool _disposed;

    private readonly Dictionary<string, int> _eyeKeyIndexMap;
    private readonly Dictionary<string, int> _faceKeyIndexMap;

    // Sensitivity sliders and reset buttons are disabled while auto-calibration drives the bounds
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResetMinimumsCommand), nameof(ResetMaximumsCommand))]
    private bool _isManualCalibrationEnabled;

    public CalibrationViewModel(EyePipelineManager eyePipelineManager)
    {
        _settingsService = Ioc.Default.GetService<ILocalSettingsService>()!;
        _calibrationService = Ioc.Default.GetService<ICalibrationService>()!;
        _processingLoopService = Ioc.Default.GetService<ProcessingLoopService>()!;

        EyeSettings =
        [
            new("LeftEyeLid"),
            new("RightEyeLid"),
            //new ("LeftEyeWiden"),
            //new ("LeftEyeLower"),
            //new ("LeftEyeBrow"),
            //new ("RightEyeWiden"),
            //new ("RightEyeLower"),
            //new ("RightEyeBrow"),
        ];

        JawSettings =
        [
            new("JawOpen"),
            new("JawForward"),
            new("JawLeft"),
            new("JawRight")
        ];

        CheekSettings =
        [
            new("CheekPuffLeft"),
            new("CheekPuffRight"),
            new("CheekSuckLeft"),
            new("CheekSuckRight")
        ];

        NoseSettings =
        [
            new("NoseSneerLeft"),
            new("NoseSneerRight")
        ];

        MouthSettings =
        [
            new("MouthFunnel"),
            new("MouthPucker"),
            new("MouthLeft"),
            new("MouthRight"),
            new("MouthRollUpper"),
            new("MouthRollLower"),
            new("MouthShrugUpper"),
            new("MouthShrugLower"),
            new("MouthClose"),
            new("MouthSmileLeft"),
            new("MouthSmileRight"),
            new("MouthFrownLeft"),
            new("MouthFrownRight"),
            new("MouthDimpleLeft"),
            new("MouthDimpleRight"),
            new("MouthUpperUpLeft"),
            new("MouthUpperUpRight"),
            new("MouthLowerDownLeft"),
            new("MouthLowerDownRight"),
            new("MouthPressLeft"),
            new("MouthPressRight"),
            new("MouthStretchLeft"),
            new("MouthStretchRight")
        ];

        TongueSettings =
        [
            new("TongueOut"),
            new("TongueUp"),
            new("TongueDown"),
            new("TongueLeft"),
            new("TongueRight"),
            new("TongueRoll"),
            new("TongueBendDown"),
            new("TongueCurlUp"),
            new("TongueSquish"),
            new("TongueFlat"),
            new("TongueTwistLeft"),
            new("TongueTwistRight")
        ];

        // Convert dictionary order into index mapping
        _eyeKeyIndexMap = new Dictionary<string, int>
        {
            { "LeftEyeX", 0 },
            { "LeftEyeY", 1 },
            { "LeftEyeLid", 2 },
            //{ "LeftEyeWiden", },
            //{ "LeftEyeLower",  },
            //{ "LeftEyeBrow", },
            { "RightEyeX", 3 },
            { "RightEyeY", 4 },
            { "RightEyeLid", 5 },
            //{ "RightEyeWiden", },
            //{ "RightEyeLower",  },
            //{ "RightEyeBrow", },
        };

        _faceKeyIndexMap = ParameterSenderService.FaceExpressionMap.Keys
            .Select((key, index) => new { key, index })
            .ToDictionary(x => x.key, x => x.index);

        foreach (var setting in AllSettings())
            setting.PropertyChanged += OnSettingChanged;

        _processingLoopService.ExpressionChangeEvent += ExpressionUpdateHandler;
        _calibrationService.AutoCalibrationReset += OnAutoCalibrationReset;
        _calibrationService.AutoCalibrationEnabledChanged += OnAutoCalibrationEnabledChanged;
        IsManualCalibrationEnabled = !_calibrationService.AutoCalibrationEnabled;

        LoadInitialSettings();
        _settingsService.Load(this);
        _previewTimer.Tick += RefreshPreview;
        _previewTimer.Start();
    }

    private IEnumerable<SliderBindableSetting> AllSettings() =>
        EyeSettings.Concat(JawSettings).Concat(CheekSettings)
            .Concat(NoseSettings).Concat(MouthSettings).Concat(TongueSettings);

    private void OnAutoCalibrationReset()
    {
        // Called on the UI thread from the toggle handler.
        // Must run synchronously so sliders show the 0.5 seed values
        // BEFORE auto-cal tracking is enabled and pushes them.
        if (Dispatcher.UIThread.CheckAccess())
            LoadInitialSettings();
        else
            Dispatcher.UIThread.Post(LoadInitialSettings);
    }

    private void OnAutoCalibrationEnabledChanged(bool enabled)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            IsManualCalibrationEnabled = !enabled;
            LoadInitialSettings();
        });
    }

    private void ExpressionUpdateHandler(ProcessingLoopService.Expressions expressions)
    {
        if (expressions.FaceExpression != null)
            Interlocked.Exchange(ref _latestFace, expressions.FaceExpression);
        if (expressions.EyeExpression != null)
            Interlocked.Exchange(ref _latestEye, expressions.EyeExpression);
    }

    private void RefreshPreview(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _latestFace, null) is { } face)
        {
            ApplyCurrentFaceExpressionValues(face, CheekSettings);
            ApplyCurrentFaceExpressionValues(face, MouthSettings);
            ApplyCurrentFaceExpressionValues(face, JawSettings);
            ApplyCurrentFaceExpressionValues(face, NoseSettings);
            ApplyCurrentFaceExpressionValues(face, TongueSettings);
        }
        if (Interlocked.Exchange(ref _latestEye, null) is { } eye)
            ApplyCurrentEyeExpressionValues(eye, EyeSettings);
    }

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_refreshingBounds || sender is not SliderBindableSetting setting || _calibrationService.AutoCalibrationEnabled) return;

        if (e.PropertyName is nameof(SliderBindableSetting.Lower))
        {
            _calibrationService.SetExpression(setting.Name + "Lower", setting.Lower);
        }

        if (e.PropertyName is nameof(SliderBindableSetting.Upper))
        {
            _calibrationService.SetExpression(setting.Name + "Upper", setting.Upper);
        }
    }

    private void ApplyCurrentEyeExpressionValues(float[] values, IEnumerable<SliderBindableSetting> settings)
    {
        foreach (var setting in settings)
        {
            if (_eyeKeyIndexMap.TryGetValue(setting.Name, out var index)
                && index < values.Length)
            {
                RefreshAutoCalibrationUpper(setting);

                var weight = values[index];
                var val = Math.Clamp(
                    weight.Remap(setting.Lower, setting.Upper, setting.Min, setting.Max),
                    setting.Min,
                    setting.Max);
                setting.CurrentExpression = val;
            }
        }
    }

    private void ApplyCurrentFaceExpressionValues(float[] values, IEnumerable<SliderBindableSetting> settings)
    {
        foreach (var setting in settings)
        {
            if (_faceKeyIndexMap.TryGetValue(setting.Name, out var index)
                && index < values.Length)
            {
                RefreshAutoCalibrationUpper(setting);

                var weight = values[index];
                var val = Math.Clamp(
                    weight.Remap(setting.Lower, setting.Upper, setting.Min, setting.Max),
                    setting.Min,
                    setting.Max);
                setting.CurrentExpression = val;
            }
        }
    }

    private void RefreshAutoCalibrationUpper(SliderBindableSetting setting)
    {
        if (!_calibrationService.AutoCalibrationEnabled)
            return;

        var calParam = _calibrationService.GetExpressionSettings(setting.Name);
        var upperChanged = Math.Abs(setting.Upper - calParam.Upper) > 0.0001f;
        var lowerChanged = Math.Abs(setting.Lower - calParam.Lower) > 0.0001f;

        if (!upperChanged && !lowerChanged)
            return;

        if (upperChanged) setting.Upper = calParam.Upper;
        if (lowerChanged) setting.Lower = calParam.Lower;
    }

    [RelayCommand(CanExecute = nameof(IsManualCalibrationEnabled))]
    public void ResetMinimums()
    {
        _calibrationService.ResetMinimums();
        LoadInitialSettings();
    }

    [RelayCommand(CanExecute = nameof(IsManualCalibrationEnabled))]
    public void ResetMaximums()
    {
        _calibrationService.ResetMaximums();
        LoadInitialSettings();
    }

    private void LoadInitialSettings()
    {
        if (_disposed) return;
        _refreshingBounds = true;
        try
        {
            foreach (var setting in AllSettings())
            {
                var val = _calibrationService.GetExpressionSettings(setting.Name);
                setting.Lower = val.Lower;
                setting.Upper = val.Upper;
                setting.Min = val.Min;
                setting.Max = val.Max;
            }
        }
        finally
        {
            _refreshingBounds = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _previewTimer.Stop();
        _previewTimer.Tick -= RefreshPreview;
        _processingLoopService.ExpressionChangeEvent -= ExpressionUpdateHandler;
        _calibrationService.AutoCalibrationReset -= OnAutoCalibrationReset;
        _calibrationService.AutoCalibrationEnabledChanged -= OnAutoCalibrationEnabledChanged;
        foreach (var setting in AllSettings())
            setting.PropertyChanged -= OnSettingChanged;
    }
}
