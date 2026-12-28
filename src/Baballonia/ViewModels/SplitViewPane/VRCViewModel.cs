using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Services;
using Baballonia.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;

namespace Baballonia.ViewModels.SplitViewPane;

public record OutputModeOption(OutputMode Mode, string Header, string Description);

// The "Apps" page
public partial class VrcViewModel : ViewModelBase
{
    [ObservableProperty]
    [property: SavedSetting(OutputModeSettings.NativeEyeTrackingKey, false)]
    private bool _useNativeVrcEyeTracking;

    [ObservableProperty]
    [property: SavedSetting(OutputModeSettings.NativeFaceTrackingKey, false)]
    private bool _useNativeVrcFaceTracking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOtherAppsSelected), nameof(IsBundledVrcftSelected), nameof(IsVrchatNativeSelected))]
    private OutputModeOption? _selectedOutputMode;

    // Mirrors the bundled VRCFaceTracking output mode, saved alongside it by OutputModeSettings
    [ObservableProperty]
    private bool _useNativeVrcft;

    public List<OutputModeOption> OutputModes { get; }

    public bool IsOtherAppsSelected => SelectedOutputMode?.Mode == OutputMode.OtherApps;
    public bool IsBundledVrcftSelected => SelectedOutputMode?.Mode == OutputMode.BundledVrcft;
    public bool IsVrchatNativeSelected => SelectedOutputMode?.Mode == OutputMode.VrchatNative;

    public INativeVrcftService NativeVrcft { get; }

    private readonly ILocalSettingsService _localSettingsService;

    [ObservableProperty]
    private string? _selectedModuleMode = Resources.Firmware_Mode_Face;

    [ObservableProperty]
    private bool _vrcftDetected;

    public ObservableCollection<string> ModuleModeOptions { get; } = [
        Resources.Firmware_Mode_Both,
        Resources.Firmware_Mode_Face,
        Resources.Firmware_Mode_Eyes,
        Resources.Firmware_Mode_None
    ];

    [ObservableProperty] private string _routeStatus = "";
    [ObservableProperty] private bool _canMatchPort;
    private readonly ExternalModuleInitializer _moduleInitializer;
    private readonly IOscTarget _target;
    private bool _reading;
    private bool _restartRequired;

    public VrcViewModel(ILocalSettingsService localSettingsService, INativeVrcftService nativeVrcft,
        IOscTarget target, ExternalModuleInitializer moduleInitializer)
    {
        _moduleInitializer = moduleInitializer;
        _target = target;
        _localSettingsService = localSettingsService;
        NativeVrcft = nativeVrcft;

        OutputModes =
        [
            new(OutputMode.OtherApps, Resources.Apps_Output_OtherApps_Header, Resources.Apps_Output_OtherApps_Description),
            new(OutputMode.BundledVrcft, Resources.Apps_Output_BundledVrcft_Header, Resources.Apps_Output_BundledVrcft_Description),
            new(OutputMode.VrchatNative, Resources.Apps_Output_VrchatNative_Header, Resources.Apps_Output_VrchatNative_Description),
        ];
        if (!nativeVrcft.IsSupported)
            OutputModes.RemoveAll(o => o.Mode == OutputMode.BundledVrcft);

        var mode = OutputModeSettings.Read(localSettingsService);
        SelectedOutputMode = OutputModes.FirstOrDefault(o => o.Mode == mode) ?? OutputModes[0];

        RefreshRoute();

        // Load before saving on change: Load sets properties one at a time, and saving mid-load
        // would overwrite the not-yet-loaded ones (e.g. face tracking) with their defaults
        localSettingsService.Load(this);
        PropertyChanged += (_, p) =>
        {
            if (p.PropertyName is nameof(UseNativeVrcEyeTracking) or nameof(UseNativeVrcFaceTracking))
                localSettingsService.Save(this);
        };
    }

    partial void OnSelectedOutputModeChanged(OutputModeOption? value)
    {
        if (value is null) return;
        OutputModeSettings.Save(_localSettingsService, value.Mode);
        UseNativeVrcft = value.Mode == OutputMode.BundledVrcft;
    }

    partial void OnUseNativeVrcftChanged(bool value)
    {
        if (value && !IsBundledVrcftSelected)
        {
            if (OutputModes.FirstOrDefault(o => o.Mode == OutputMode.BundledVrcft) is { } bundled)
                SelectedOutputMode = bundled;
        }
        else if (!value && IsBundledVrcftSelected)
        {
            if (OutputModes.FirstOrDefault(o => o.Mode == OutputMode.OtherApps) is { } other)
                SelectedOutputMode = other;
        }
    }

    [RelayCommand]
    private void RefreshRoute() => ReadModule(false, null);

    [RelayCommand]
    private void MatchPort() => ReadModule(true, null);

    partial void OnSelectedModuleModeChanged(string? value)
    {
        if (!_reading && value != null && ModuleModeOptions.Contains(value))
            ReadModule(false, (value == Resources.Firmware_Mode_Both || value == Resources.Firmware_Mode_Eyes,
                value == Resources.Firmware_Mode_Both || value == Resources.Firmware_Mode_Face));
    }

    private void ReadModule(bool matchPort, (bool Eye, bool Face)? mode)
    {
        _reading = true;
        CanMatchPort = false;
        try
        {
            var module = _moduleInitializer.Refresh(out var error, mode);
            VrcftDetected = module != null;
            if (module == null)
            {
                SelectedModuleMode = null;
                RouteStatus = error ?? Resources.RouteInvalid;
                return;
            }

            if (mode.HasValue) _restartRequired = true;
            SelectedModuleMode = module.IsEyeSupported
                ? (module.IsFaceSupported ? Resources.Firmware_Mode_Both : Resources.Firmware_Mode_Eyes)
                : (module.IsFaceSupported ? Resources.Firmware_Mode_Face : Resources.Firmware_Mode_None);
            var local = IPAddress.TryParse(module.Host, out var address) && IPAddress.IsLoopback(address) &&
                IPAddress.TryParse(_target.DestinationAddress, out var destination) && address.Equals(destination);
            var port = module.Port;
            if (!module.IsEyeSupported && !module.IsFaceSupported)
                RouteStatus = Resources.RouteDisabled;
            else if (!local)
                RouteStatus = Resources.RouteCustom;
            else if (_target.InPort == port)
                RouteStatus = string.Format(Resources.RouteCollision, port);
            else
            {
                if (matchPort) _target.OutPort = port;
                CanMatchPort = _target.OutPort != port;
                RouteStatus = CanMatchPort
                    ? string.Format(Resources.RouteMismatch, _target.OutPort, port)
                    : string.Format(Resources.RouteMatch, port);
            }
            if (_restartRequired) RouteStatus += " " + Resources.RouteRestart;
        }
        finally
        {
            _reading = false;
        }
    }
}
