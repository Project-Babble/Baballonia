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

[Flags]
internal enum PreviewGroup
{
    None = 0,
    Eye = 1,
    Cheek = 2,
    Jaw = 4,
    Nose = 8,
    Mouth = 16,
    Tongue = 32
}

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
    private float[]? _displayedEye;
    private float[]? _displayedFace;
    private PreviewGroup _visibleGroups;
    private bool _refreshingBounds;
    private bool _disposed;

    private readonly (PreviewGroup Group, SliderBindableSetting Setting, int Index)[] _faceSliders;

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

        // Resolve model indices once. The slider order need not match the OSC order.
        var indices = ParameterSenderService.FaceExpressionMap.Keys.Index()
            .ToDictionary(pair => pair.Item, pair => pair.Index);
        _faceSliders =
        [
            .. CheekSettings.Select(s => (PreviewGroup.Cheek, s, indices[s.Name])),
            .. MouthSettings.Select(s => (PreviewGroup.Mouth, s, indices[s.Name])),
            .. JawSettings.Select(s => (PreviewGroup.Jaw, s, indices[s.Name])),
            .. NoseSettings.Select(s => (PreviewGroup.Nose, s, indices[s.Name])),
            .. TongueSettings.Select(s => (PreviewGroup.Tongue, s, indices[s.Name]))
        ];

        foreach (var setting in AllSettings())
            setting.PropertyChanged += OnSettingChanged;

        _processingLoopService.ExpressionChangeEvent += ExpressionUpdateHandler;
        _calibrationService.AutoCalibrationReset += OnAutoCalibrationReset;
        _calibrationService.AutoCalibrationEnabledChanged += OnAutoCalibrationEnabledChanged;
        IsManualCalibrationEnabled = !_calibrationService.AutoCalibrationEnabled;

        LoadInitialSettings();
        _settingsService.Load(this);
        _previewTimer.Tick += RefreshPreview;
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
            Volatile.Write(ref _latestFace, expressions.FaceExpression);
        if (expressions.EyeExpression != null)
            Volatile.Write(ref _latestEye, expressions.EyeExpression);
    }

    internal void SetPreviewGroups(PreviewGroup groups)
    {
        if (_disposed || _visibleGroups == groups) return;
        _visibleGroups = groups;
        if (groups == PreviewGroup.None)
        {
            _previewTimer.Stop();
            return;
        }

        // Render newly expanded groups even if the camera has since stopped.
        _displayedEye = _displayedFace = null;
        RefreshPreview(null, EventArgs.Empty);
        _previewTimer.Start();
    }

    private void RefreshPreview(object? sender, EventArgs e)
    {
        if ((_visibleGroups & ~PreviewGroup.Eye) != 0 &&
            Volatile.Read(ref _latestFace) is { } face && face != _displayedFace)
        {
            _displayedFace = face;
            foreach (var (group, setting, index) in _faceSliders)
                if ((_visibleGroups & group) != 0 && index < face.Length)
                    UpdateSlider(setting, face[index]);
        }
        if ((_visibleGroups & PreviewGroup.Eye) != 0 &&
            Volatile.Read(ref _latestEye) is { } eye && eye != _displayedEye)
        {
            _displayedEye = eye;
            if (eye.Length > 2) UpdateSlider(EyeSettings[0], eye[2]);
            if (eye.Length > 5) UpdateSlider(EyeSettings[1], eye[5]);
        }
    }

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SliderBindableSetting.Lower) or nameof(SliderBindableSetting.Upper)) ||
            _refreshingBounds || sender is not SliderBindableSetting setting || _calibrationService.AutoCalibrationEnabled) return;

        _calibrationService.SetExpression(setting.Name + e.PropertyName,
            e.PropertyName == nameof(SliderBindableSetting.Lower) ? setting.Lower : setting.Upper);
    }

    private void UpdateSlider(SliderBindableSetting setting, float weight)
    {
        RefreshAutoCalibrationUpper(setting);
        setting.CurrentExpression = Math.Clamp(
            weight.Remap(setting.Lower, setting.Upper, setting.Min, setting.Max),
            setting.Min, setting.Max);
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
