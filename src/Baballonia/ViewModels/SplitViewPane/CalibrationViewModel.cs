using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Models;
using Baballonia.Services;
using Baballonia.Services.Calibration;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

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

    public ObservableCollection<CalibrationProfileInfo> Profiles { get; } = [];
    public ObservableCollection<EyeModelOption> AvailableEyeModels { get; } = [];

    private ILocalSettingsService _settingsService { get; }
    private readonly ICalibrationService _calibrationService;
    private readonly ProcessingLoopService _processingLoopService;
    private readonly EyePipelineManager _eyePipelineManager;
    // Separate latest values prevent a busy face camera from displacing an eye update.
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private float[]? _latestEye;
    private float[]? _latestFace;
    private float[]? _displayedEye;
    private float[]? _displayedFace;
    private PreviewGroup _visibleGroups;
    private bool _refreshingBounds;
    private bool _syncingProfileSelection;
    private bool _syncingEyeModelSelection;
    private bool _isRenamingProfile;
    private bool _disposed;

    private readonly (PreviewGroup Group, SliderBindableSetting Setting, int Index)[] _faceSliders;

    // Sensitivity sliders and reset buttons are disabled while auto-calibration drives the bounds
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResetMinimumsCommand), nameof(ResetMaximumsCommand), nameof(ResetToGenericDefaultCommand))]
    private bool _isManualCalibrationEnabled;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BeginRenameProfileCommand), nameof(DeleteProfileCommand))]
    private CalibrationProfileInfo? _selectedProfile;

    [ObservableProperty]
    private EyeModelOption? _selectedEyeModel;

    [ObservableProperty]
    private bool _isEditingProfileName;

    [ObservableProperty]
    private string _profileNameInput = string.Empty;

    [ObservableProperty]
    private string _profileNamePromptLabel = "New Profile Name";

    [ObservableProperty]
    private string _profileStatusMessage = string.Empty;

    public CalibrationViewModel(EyePipelineManager eyePipelineManager)
    {
        _eyePipelineManager = eyePipelineManager;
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
        _calibrationService.ProfilesChanged += OnProfilesChanged;
        _calibrationService.ActiveProfileChanged += OnActiveProfileChanged;
        _eyePipelineManager.EyeModelChanged += OnEyeModelChanged;
        IsManualCalibrationEnabled = !_calibrationService.AutoCalibrationEnabled;

        RefreshProfilesList();
        RefreshAvailableEyeModels();
        LoadInitialSettings();
        _settingsService.Load(this);
        _previewTimer.Tick += RefreshPreview;
    }

    private IEnumerable<SliderBindableSetting> AllSettings() =>
        EyeSettings.Concat(JawSettings).Concat(CheekSettings)
            .Concat(NoseSettings).Concat(MouthSettings).Concat(TongueSettings);

    private bool CanModifySelectedProfile() => SelectedProfile is { IsBuiltIn: false };

    partial void OnSelectedProfileChanged(CalibrationProfileInfo? value)
    {
        if (_disposed || _syncingProfileSelection || value == null)
            return;

        if (string.Equals(_calibrationService.ActiveProfile.Id, value.Id, StringComparison.Ordinal))
            return;

        try
        {
            var active = _calibrationService.SelectProfile(value.Id);
            LoadInitialSettings();
            RefreshAvailableEyeModels();
            ProfileStatusMessage = $"Switched to profile '{active.Name}'.";
            _ = ApplyProfileEyeModelAsync(active.EyeModelPath);
        }
        catch (Exception ex)
        {
            ProfileStatusMessage = $"Could not switch profile: {ex.Message}";
            RefreshProfilesList();
        }
    }

    partial void OnSelectedEyeModelChanged(EyeModelOption? value)
    {
        if (_disposed || _syncingEyeModelSelection || value == null)
            return;

        _ = ApplySelectedEyeModelOptionAsync(value);
    }

    private async Task ApplySelectedEyeModelOptionAsync(EyeModelOption option)
    {
        try
        {
            if (option.IsDefault)
            {
                await _eyePipelineManager.SelectDefaultModelAsync();
                _calibrationService.SetActiveProfileEyeModel(EyePipelineManager.DefaultEyeModelName);
                if (!_disposed)
                    ProfileStatusMessage = $"Using {EyePipelineManager.DefaultEyeModelDisplayName}.";
            }
            else
            {
                await _eyePipelineManager.SelectModelAsync(option.Path);
                _calibrationService.SetActiveProfileEyeModel(option.Path);
                if (!_disposed)
                    ProfileStatusMessage = $"Loaded eye model '{option.DisplayName}'.";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ProfileStatusMessage = $"Could not load eye model '{option.DisplayName}': {ex.Message}";
                RefreshAvailableEyeModels();
            }
        }
    }

    private async Task ApplyProfileEyeModelAsync(string? eyeModelPath)
    {
        if (!Utils.IsSupportedDesktopOS || _disposed)
            return;

        try
        {
            if (EyePipelineManager.IsDefaultModelPath(eyeModelPath))
            {
                if (!EyePipelineManager.IsDefaultModelPath(_eyePipelineManager.ActiveEyeModelPath))
                    await _eyePipelineManager.SelectDefaultModelAsync();
                return;
            }

            var resolved = EyePipelineManager.ResolveEyeModelPath(
                eyeModelPath, Utils.ModelsDirectory, AppContext.BaseDirectory, out _);
            if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
            {
                if (!string.Equals(resolved, _eyePipelineManager.ActiveEyeModelPath, StringComparison.OrdinalIgnoreCase))
                    await _eyePipelineManager.SelectModelAsync(resolved);
            }
            else
            {
                await _eyePipelineManager.SelectDefaultModelAsync();
                if (!_disposed)
                    ProfileStatusMessage = "Profile's saved eye model was not found; using Generic Default.";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
                ProfileStatusMessage = $"Could not load profile eye model: {ex.Message}";
        }
    }

    [RelayCommand]
    private void BeginCreateProfile()
    {
        _isRenamingProfile = false;
        ProfileNamePromptLabel = "New Avatar Profile Name";
        ProfileNameInput = string.Empty;
        IsEditingProfileName = true;
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedProfile))]
    private void BeginRenameProfile()
    {
        if (SelectedProfile is not { IsBuiltIn: false } current)
            return;

        _isRenamingProfile = true;
        ProfileNamePromptLabel = "Rename Profile";
        ProfileNameInput = current.Name;
        IsEditingProfileName = true;
    }

    [RelayCommand]
    private void ConfirmProfileName()
    {
        var name = ProfileNameInput.Trim();
        if (string.IsNullOrEmpty(name))
        {
            ProfileStatusMessage = "Please enter a profile name.";
            return;
        }

        try
        {
            if (_isRenamingProfile && SelectedProfile is { IsBuiltIn: false } current)
            {
                var renamed = _calibrationService.RenameProfile(current.Id, name);
                ProfileStatusMessage = $"Renamed profile to '{renamed.Name}'.";
            }
            else
            {
                var created = _calibrationService.CreateProfile(name, copyFromCurrent: false);
                ProfileStatusMessage = $"Created profile '{created.Name}' from Generic Default.";
                _ = ApplyProfileEyeModelAsync(created.EyeModelPath);
            }

            IsEditingProfileName = false;
            ProfileNameInput = string.Empty;
            RefreshProfilesList();
            RefreshAvailableEyeModels();
            LoadInitialSettings();
        }
        catch (Exception ex)
        {
            ProfileStatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void CancelProfileName()
    {
        IsEditingProfileName = false;
        ProfileNameInput = string.Empty;
    }

    [RelayCommand]
    private void DuplicateProfile()
    {
        if (SelectedProfile is not { } current)
            return;

        try
        {
            var copy = _calibrationService.DuplicateProfile(current.Id);
            RefreshProfilesList();
            RefreshAvailableEyeModels();
            LoadInitialSettings();
            ProfileStatusMessage = $"Created copy '{copy.Name}'.";
        }
        catch (Exception ex)
        {
            ProfileStatusMessage = $"Could not duplicate profile: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedProfile))]
    private void DeleteProfile()
    {
        if (SelectedProfile is not { IsBuiltIn: false } current)
            return;

        var deletedName = current.Name;
        if (_calibrationService.DeleteProfile(current.Id))
        {
            IsEditingProfileName = false;
            RefreshProfilesList();
            RefreshAvailableEyeModels();
            LoadInitialSettings();
            ProfileStatusMessage = $"Deleted profile '{deletedName}'. Switched to '{_calibrationService.ActiveProfile.Name}'.";
            _ = ApplyProfileEyeModelAsync(_calibrationService.ActiveProfile.EyeModelPath);
        }
    }

    [RelayCommand(CanExecute = nameof(IsManualCalibrationEnabled))]
    private async Task ResetToGenericDefaultAsync()
    {
        _calibrationService.ResetActiveProfileToGenericDefault();
        LoadInitialSettings();
        if (Utils.IsSupportedDesktopOS)
        {
            try
            {
                await _eyePipelineManager.SelectDefaultModelAsync();
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    ProfileStatusMessage = $"Reset sliders, but could not load default eye model: {ex.Message}";
                return;
            }
        }
        RefreshAvailableEyeModels();
        if (!_disposed)
            ProfileStatusMessage = $"Reset '{_calibrationService.ActiveProfile.Name}' to Generic Default.";
    }

    [RelayCommand]
    private async Task UseGenericEyeModelAsync()
    {
        try
        {
            await _eyePipelineManager.SelectDefaultModelAsync();
            _calibrationService.SetActiveProfileEyeModel(EyePipelineManager.DefaultEyeModelName);
            RefreshAvailableEyeModels();
            if (!_disposed)
                ProfileStatusMessage = $"Using {EyePipelineManager.DefaultEyeModelDisplayName}.";
        }
        catch (Exception ex)
        {
            if (!_disposed)
                ProfileStatusMessage = $"Could not switch to Generic Default eye model: {ex.Message}";
        }
    }

    internal async Task BrowseEyeModelAsync(IStorageProvider storage)
    {
        if (_disposed)
            return;

        try
        {
            using var folder = await storage.TryGetFolderFromPathAsync(Utils.ModelsDirectory);
            if (_disposed) return;

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Eye Calibration ONNX Model",
                AllowMultiple = false,
                SuggestedStartLocation = folder,
                FileTypeFilter = [new FilePickerFileType("ONNX Models") { Patterns = ["*.onnx"] }]
            });
            if (files.Count == 0) return;

            using var file = files[0];
            if (_disposed) return;

            var modelPath = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(modelPath)) return;

            var persisted = await _eyePipelineManager.SelectModelAndPersistAsync(modelPath);
            _calibrationService.SetActiveProfileEyeModel(persisted);
            RefreshAvailableEyeModels();
            if (!_disposed)
                ProfileStatusMessage = $"Saved & loaded eye model '{Path.GetFileName(persisted)}' for '{_calibrationService.ActiveProfile.Name}'.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed)
                ProfileStatusMessage = $"Could not load eye model: {ex.Message}";
        }
    }

    private void RefreshProfilesList()
    {
        if (_disposed) return;
        _syncingProfileSelection = true;
        try
        {
            var latest = _calibrationService.Profiles;
            var active = _calibrationService.ActiveProfile;

            // Update the ObservableCollection in place instead of calling Clear().
            // Clearing while Avalonia's ComboBox is committing a selection blanks its
            // SelectionBoxItem, and re-assigning an equal record suppresses PropertyChanged.
            SyncCollectionInPlace(Profiles, latest);

            var target = Profiles.FirstOrDefault(p => string.Equals(p.Id, active.Id, StringComparison.Ordinal))
                ?? Profiles.FirstOrDefault();

            if (!Equals(SelectedProfile, target))
                SelectedProfile = target;
            else
                OnPropertyChanged(nameof(SelectedProfile));
        }
        finally
        {
            _syncingProfileSelection = false;
        }
    }

    private void RefreshAvailableEyeModels()
    {
        if (_disposed) return;
        _syncingEyeModelSelection = true;
        try
        {
            var options = EyePipelineManager.GetAvailableEyeModels().ToList();
            var desiredPath = _calibrationService.ActiveProfile.EyeModelPath;
            if (string.IsNullOrWhiteSpace(desiredPath))
                desiredPath = _settingsService.ReadSetting<string>("EyeHome_EyeModel", EyePipelineManager.DefaultEyeModelName);

            EyeModelOption? match = null;
            if (EyePipelineManager.IsDefaultModelPath(desiredPath))
            {
                match = options.FirstOrDefault(m => m.IsDefault);
            }
            else if (!string.IsNullOrWhiteSpace(desiredPath))
            {
                var fileName = Path.GetFileName(desiredPath);
                match = options.FirstOrDefault(m =>
                    string.Equals(m.Path, desiredPath, StringComparison.OrdinalIgnoreCase) ||
                    (!m.IsDefault && string.Equals(Path.GetFileName(m.Path), fileName, StringComparison.OrdinalIgnoreCase)));

                if (match == null && File.Exists(desiredPath))
                {
                    match = new EyeModelOption(fileName, desiredPath, false);
                    options.Add(match);
                }
            }

            SyncCollectionInPlace(AvailableEyeModels, options);

            var target = match ?? AvailableEyeModels.FirstOrDefault();
            if (!Equals(SelectedEyeModel, target))
                SelectedEyeModel = target;
            else
                OnPropertyChanged(nameof(SelectedEyeModel));
        }
        finally
        {
            _syncingEyeModelSelection = false;
        }
    }

    private static void SyncCollectionInPlace<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < target.Count)
            {
                if (!EqualityComparer<T>.Default.Equals(target[i], desired[i]))
                    target[i] = desired[i];
            }
            else
            {
                target.Add(desired[i]);
            }
        }

        while (target.Count > desired.Count)
            target.RemoveAt(target.Count - 1);
    }

    private void OnProfilesChanged()
    {
        void Apply()
        {
            if (_disposed) return;
            RefreshProfilesList();
            RefreshAvailableEyeModels();
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void OnActiveProfileChanged()
    {
        void Apply()
        {
            if (_disposed) return;
            RefreshProfilesList();
            RefreshAvailableEyeModels();
            LoadInitialSettings();
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private void OnEyeModelChanged(string _)
    {
        void Apply()
        {
            if (_disposed) return;
            RefreshAvailableEyeModels();
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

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
        var value = Math.Clamp(
            weight.Remap(setting.Lower, setting.Upper, setting.Min, setting.Max),
            setting.Min, setting.Max);
        if (MathF.Abs(setting.CurrentExpression - value) > 0.002f)
            setting.CurrentExpression = value;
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
        _calibrationService.ProfilesChanged -= OnProfilesChanged;
        _calibrationService.ActiveProfileChanged -= OnActiveProfileChanged;
        _eyePipelineManager.EyeModelChanged -= OnEyeModelChanged;
        foreach (var setting in AllSettings())
            setting.PropertyChanged -= OnSettingChanged;
    }
}
