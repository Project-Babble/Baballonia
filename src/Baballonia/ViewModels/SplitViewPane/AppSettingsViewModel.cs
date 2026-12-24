using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Services;
using Baballonia.Services.Inference;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading.Tasks;

namespace Baballonia.ViewModels.SplitViewPane;

public partial class AppSettingsViewModel : ViewModelBase, IDisposable
{
    [ObservableProperty]
    [property: SavedSetting("AppSettings_RecalibrateAddress", "/avatar/parameters/etvr_recalibrate")]
    private string _recalibrateAddress;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_RecenterAddress", "/avatar/parameters/etvr_recenter")]
    private string _recenterAddress;

    // Save(this) persists every [SavedSetting], even when the text box contains an invalid edit.
    // Keep this field out of that bulk save and commit it only after validating the OSC address.
    private const string OscPrefixKey = "AppSettings_OSCPrefix";

    [ObservableProperty]
    private string _oscPrefix;

    [ObservableProperty]
    private IBrush _oscPrefixBackgroundColor;

    private bool _isOscPrefixValid = true;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_OneEuroEnabled", true)]
    private bool _oneEuroMinEnabled;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_OneEuroMinFreqCutoff", 0.5f)]
    private float _oneEuroMinFreqCutoff;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_OneEuroSpeedCutoff", 3f)]
    private float _oneEuroSpeedCutoff;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_UseDFR", false)]
    private bool _useDFR;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_UseGPU", true)]
    private bool _useGPU;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_SteamVRAutoStart", true)]
    private bool _steamvrAutoStart;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_CheckForUpdates", false)]
    private bool _checkForUpdates;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_ShareEyeData", false)]
    private bool _shareEyeData;

    [ObservableProperty]
    private string _logLevel;

    public ObservableCollection<string> LowestLogLevel { get; } =
    [
        Resources.Settings_LogLevel_Debug,
        Resources.Settings_LogLevel_Information,
        Resources.Settings_LogLevel_Warning,
        Resources.Settings_LogLevel_Error
    ];

    [ObservableProperty]
    [property: SavedSetting("AppSettings_AdvancedOptions", false)]
    private bool _advancedOptions;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_StabilizeEyes", true)]
    private bool _stabilizeEyes;

    [ObservableProperty]
    [property: SavedSetting("AppSettings_AutoCalibrationEnabled", false)]
    private bool _autoCalibrationEnabled;

    [ObservableProperty] private bool _onboardingEnabled;

    public string MachineID => _identityService.GetUniqueUserId();

    public IOscTarget OscTarget { get; }

    private readonly FacePipelineManager _facePipelineManager;
    private readonly EyePipelineManager _eyePipelineManager;
    private readonly IIdentityService _identityService;
    private readonly ILogger<AppSettingsViewModel> _logger;
    private readonly ILocalSettingsService _localSettingsService;
    private readonly IThemeSelectorService _themeSelectorService;
    private readonly OpenVRService _openVrService;
    private readonly ICalibrationService _calibrationService;

    public AppSettingsViewModel(
        FacePipelineManager facePipelineManager,
        EyePipelineManager eyePipelineManager,
        ILocalSettingsService localSettingsService,
        IOscTarget oscTarget,
        IIdentityService identityService,
        GithubService githubService,
        ParameterSenderService parameterSenderService,
        ILogger<AppSettingsViewModel> logger,
        IThemeSelectorService themeSelectorService,
        ICalibrationService calibrationService)
    {
        OscTarget = oscTarget;
        _localSettingsService = localSettingsService;
        _themeSelectorService = themeSelectorService;
        _facePipelineManager = facePipelineManager;
        _eyePipelineManager = eyePipelineManager;
        _identityService = identityService;
        _logger = logger;
        _calibrationService = calibrationService;
        _localSettingsService.Load(this);
        OscPrefix = _localSettingsService.ReadSetting(OscPrefixKey, "");

        LogLevel = _localSettingsService.ReadSetting("AppSettings_LogLevel", "Debug");

        // Sync persisted auto-calibration state to service
        _calibrationService.AutoCalibrationEnabled = AutoCalibrationEnabled;

        // Handle edge case where OSC port is used and the system freaks out
        if (OscTarget.OutPort == 0)
        {
            const int port = 8888;
            OscTarget.OutPort = port;
            _localSettingsService.SaveSetting("OSCOutPort", port);
        }

        OnboardingEnabled = Utils.IsSupportedDesktopOS;

        _themeSelectorService.ThemeChanged += OnThemeChanged;
        PropertyChanged += OnSettingsChanged;
    }

    public void Dispose()
    {
        _themeSelectorService.ThemeChanged -= OnThemeChanged;
        PropertyChanged -= OnSettingsChanged;
    }

    private void OnThemeChanged(ThemeVariant variant)
    {
        // Keep the validation color for an invalid OSC prefix.
        if (_isOscPrefixValid)
            SetOscPrefixBackgroundColor(variant);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(OscPrefixBackgroundColor) or nameof(OscPrefix))
            return;

        _localSettingsService.Save(this);
        // Unrelated settings should preserve each filter's tracking history.
        if (args.PropertyName is nameof(OneEuroMinEnabled) or nameof(OneEuroMinFreqCutoff) or nameof(OneEuroSpeedCutoff))
        {
            _facePipelineManager.LoadFilter();
            _eyePipelineManager.LoadFilter();
        }
        else if (args.PropertyName == nameof(StabilizeEyes))
        {
            _eyePipelineManager.LoadEyeStabilization();
        }
    }

    partial void OnLogLevelChanged(string value)
    {
        var prev = _localSettingsService.ReadSetting("AppSettings_LogLevel", value);
        if (prev == value)
            return;

        var newLogLevel = value switch
        {
            var v when v == Resources.Settings_LogLevel_Debug => "Debug",
            var v when v == Resources.Settings_LogLevel_Information => "Information",
            var v when v == Resources.Settings_LogLevel_Warning => "Warning",
            var v when v == Resources.Settings_LogLevel_Error => "Error",
            _ => "Debug"
        };
        _localSettingsService.SaveSetting("AppSettings_LogLevel", newLogLevel);
    }

    partial void OnOscPrefixChanged(string value)
    {
        _isOscPrefixValid = TrackingOscPackets.IsValidPrefix(value);

        if (_isOscPrefixValid)
        {
            _localSettingsService.SaveSetting(OscPrefixKey, value);
            SetOscPrefixBackgroundColor(Application.Current!.ActualThemeVariant);
            return;
        }

        OscPrefixBackgroundColor = new SolidColorBrush(Colors.PaleVioletRed);
    }

    private void SetOscPrefixBackgroundColor(ThemeVariant theme)
    {
        // Workaround to get proper SystemChromeMediumColor color
        OscPrefixBackgroundColor = theme.ToString() switch
        {
            "Light" => new SolidColorBrush(Colors.White),
            "Dark" => SolidColorBrush.Parse("#ff202020"),
            _ => OscPrefixBackgroundColor
        };
    }

    partial void OnSteamvrAutoStartChanged(bool value)
    {
        var readValue = _localSettingsService.ReadSetting("AppSettings_SteamVRAutoStart", value);
        if (readValue == value || _openVrService == null)
            return;

        try
        {
            _openVrService.SteamvrAutoStart = value;
            _localSettingsService.SaveSetting("AppSettings_SteamVRAutoStart", value);
        }
        catch (Exception e)
        {
            _logger.LogError("DLL not found!", e);
        }
    }

    partial void OnAutoCalibrationEnabledChanged(bool value)
    {
        // Loading saved settings raises this too; don't wipe learned ranges if nothing changed
        if (_calibrationService.AutoCalibrationEnabled == value)
            return;

        if (value)
        {
            // Reset seeds BEFORE enabling tracking, so the UI can
            // refresh to show 0.5 seed values before they get pushed
            _calibrationService.ResetAutoCalibration();
            _calibrationService.AutoCalibrationEnabled = true;
        }
        else
        {
            _calibrationService.AutoCalibrationEnabled = false;
        }
    }

    async partial void OnUseGPUChanged(bool value)
    {
        var prev = _localSettingsService.ReadSetting("AppSettings_UseGPU", value);
        if (prev == value)
            return;

        try
        {
            _localSettingsService.SaveSetting("AppSettings_UseGPU", value);
            await Task.WhenAll(_eyePipelineManager.ReloadIfStartedAsync(),
                _facePipelineManager.ReloadIfStartedAsync());
        }
        catch (Exception e)
        {
            _logger.LogError("", e);
        }
    }
}
