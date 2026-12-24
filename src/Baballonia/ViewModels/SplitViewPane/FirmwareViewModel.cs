using Avalonia.Controls;
using Avalonia.Threading;
using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Models;
using Baballonia.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.ViewModels.SplitViewPane;

// TODO: New firmware now exposes the restart command. Possible automation to restart the board automatically after mode switch.
// caveat: it changes the com port
// possible solution: before restarting query and store the serial number and rescan the boards automatically assigning the one with the same serial as selected

public partial class FirmwareViewModel : ViewModelBase, IDisposable
{
    private readonly FirmwareService _firmwareService;
    private readonly ILogger<FirmwareViewModel> _logger;
    private readonly Dictionary<string, IFirmwareSession> _firmwareSessions = new();
    private readonly HashSet<IFirmwareSession> _paused = new();
    private bool _disposed;
    private bool _connecting;
    private readonly Dictionary<string, CancellationTokenSource> _animationCancellationTokens = new();
    private readonly FirmwareSessionFactory _firmwareSessionFactory;

    [ObservableProperty] private ObservableCollection<string> _availableSerialPorts = [];

    [ObservableProperty] private ObservableCollection<string> _availableWifiNetworks = [];

    [ObservableProperty] private ObservableCollection<string> _availableFirmwareTypes = [];

    [ObservableProperty] private int _selectedFirmwareIndex;

    private readonly string _bundledFirmwarePath = Path.Combine(
        AppContext.BaseDirectory,
        "Firmware",
        "Binaries");

    public string CustomFirmwarePath;

    [ObservableProperty] private string? _selectedSerialPort;

    [ObservableProperty] private string? _trackerComboBox = Resources.Firmware_TrackerComboBox_Default;

    [ObservableProperty] private string _wifiSsid;

    [ObservableProperty] private string _wifiPassword;

    // [ObservableProperty]
    // private string _mdns = "openiris";

    [ObservableProperty] private bool _isDeviceSelectionPresent;

    [ObservableProperty] private bool _isValidDeviceSelected;

    [ObservableProperty] private bool _isFlashing;

    [ObservableProperty] private bool _isFinished;

    [ObservableProperty] private string? _modeSetButton = Resources.Firmware_ModeSetButton_Default;

    [ObservableProperty] private string? _wifiSetButton = Resources.Firmware_WifiSetButton_Default;

    [ObservableProperty] private string? _wifiScanButton = Resources.Firmware_WifiScanButton_Default;

    [ObservableProperty] private string? _selectTracker = Resources.Firmware_SelectTracker_Default;

    [ObservableProperty] private bool _hasScanned;

    [ObservableProperty] private string? _onRefreshDevicesButton = Resources.Firmware_RefreshDevices_Default;

    [ObservableProperty] private object? _deviceModeSelectedItem;

    public FirmwareViewModel(FirmwareSessionFactory firmwareSessionFactory, FirmwareService firmwareService,
        ILogger<FirmwareViewModel> logger)
    {
        _firmwareService = firmwareService;
        _logger = logger;
        _firmwareSessionFactory = firmwareSessionFactory;
        AvailableFirmwareTypes.Clear();
        var binaries = Directory.
            GetFiles(_bundledFirmwarePath, "*.bin").
            OrderByDescending(x => x); // descending version number
        foreach (var bin in binaries)
        {
            AvailableFirmwareTypes.Add(Path.GetFileName(bin));
        }
    }

    private readonly ProgressBar _progressBar;

    private async Task AnimateEllipsesAsync(string baseText, string propertyName,
        CancellationToken cancellationToken = default)
    {
        var ellipsesStates = new[] { ".", "..", "..." };
        var currentIndex = 0;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var animatedText = $"{baseText}{ellipsesStates[currentIndex]}";

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    switch (propertyName)
                    {
                        case nameof(OnRefreshDevicesButton):
                            OnRefreshDevicesButton = animatedText;
                            break;
                        case nameof(WifiScanButton):
                            WifiScanButton = animatedText;
                            break;
                        case nameof(ModeSetButton):
                            ModeSetButton = animatedText;
                            break;
                        case nameof(WifiSetButton):
                            WifiSetButton = animatedText;
                            break;
                    }
                });

                currentIndex = (currentIndex + 1) % ellipsesStates.Length;
                await Task.Delay(500, cancellationToken); // Update every 500ms
            }
        }
        catch (OperationCanceledException)
        {
            // Animation was canceled, which is expected
        }
    }

    private void StartButtonAnimation(string baseText, string propertyName)
    {
        StopButtonAnimation(propertyName);

        var cts = new CancellationTokenSource();
        _animationCancellationTokens[propertyName] = cts;

        _ = AnimateEllipsesAsync(baseText, propertyName, cts.Token);
    }

    private void StopButtonAnimation(string propertyName)
    {
        if (!_animationCancellationTokens.TryGetValue(propertyName, out var cts)) return;
        cts.Cancel();
        cts.Dispose();
        _animationCancellationTokens.Remove(propertyName);
    }

    partial void OnSelectedSerialPortChanged(string? oldValue, string? newValue)
    {
        IsDeviceSelectionPresent = !string.IsNullOrEmpty(newValue);
        // Typing in the editable combo box invalidates the *previous* connection.
        IsValidDeviceSelected = false;
    }

    [RelayCommand]
    private async Task SelectSerialPort()
    {
        var port = SelectedSerialPort;
        if (string.IsNullOrEmpty(port) || !CanConnect(port) || RefreshSerialPortsCommand.IsRunning || IsFlashing)
            return;

        _connecting = true;
        try
        {
            if (!_firmwareSessions.TryGetValue(port, out var session))
            {
                session = await _firmwareSessionFactory.TryOpenSessionAsync(port);
                if (_disposed || port != SelectedSerialPort)
                {
                    session?.Dispose();
                    return;
                }
                if (session != null) _firmwareSessions.Add(port, session);
            }

            if (session?.Version == new Version(0, 0, 0))
            {
                _paused.Add(session);
                var res = await TrySendCommandAsync(new FirmwareRequests.SetPausedRequest(true),
                    TimeSpan.FromSeconds(5));
                if (_disposed || port != SelectedSerialPort) return;
                IsValidDeviceSelected = res.IsSuccess;
            }
            else
            {
                IsValidDeviceSelected = session?.Version >= new Version(0, 2, 0);
            }

        }
        finally
        {
            _connecting = false;
        }

        SelectTracker = IsValidDeviceSelected ?
            Resources.Firmware_SelectTracker_Connected :
            Resources.Firmware_SelectTracker_NoResponse;
        await Task.Delay(3000);
        SelectTracker = Resources.Firmware_SelectTracker_Default;
    }

    // Plucked from SerialCameraCaptureFactory.cs
    private bool CanConnect(string address)
    {
        var lowered = address.ToLower();
        return lowered.StartsWith("com") ||
               lowered.StartsWith("/dev/tty") ||
               lowered.StartsWith("/dev/cu") ||
               lowered.StartsWith("/dev/ttyacm");
    }

    [RelayCommand]
    private async Task RefreshSerialPorts()
    {
        if (_connecting || IsFlashing) return;
        IsValidDeviceSelected = false;
        AvailableSerialPorts.Clear();
        StartButtonAnimation(Resources.Firmware_RefreshDevices_Refreshing, nameof(OnRefreshDevicesButton));
        try
        {
            await ReleaseSessionsAsync();
            if (_disposed) return;

            var candidates = await Task.Run(_firmwareSessionFactory.TryOpenAllSessionsAsync);
            if (_disposed)
            {
                foreach (var mapping in candidates) mapping.Session.Dispose();
                return;
            }

            // The page owns these sessions. Only change its collections on the UI thread.
            TrackerComboBox = string.Format(Resources.Firmware_RefreshDevices_Found, candidates.Count);
            foreach (var mappings in candidates)
            {
                _firmwareSessions.Add(mappings.Port, mappings.Session);
                AvailableSerialPorts.Add(mappings.Port);
            }
        }
        finally
        {
            StopButtonAnimation(nameof(OnRefreshDevicesButton));
            OnRefreshDevicesButton = Resources.Firmware_RefreshDevices_Default;
        }
    }

    [RelayCommand]
    private async Task RefreshWifiNetworks()
    {
        if (SelectedSerialPort is not { } port || !_firmwareSessions.TryGetValue(port, out var session)) return;
        AvailableWifiNetworks.Clear();

        StartButtonAnimation(Resources.Firmware_WifiScanButton_Scanning, nameof(WifiScanButton));

        var response = await session.SendCommandAsync(new FirmwareRequests.ScanWifiRequest(), TimeSpan.FromSeconds(30));
        if (!response.IsSuccess)
        {
            StopButtonAnimation(nameof(WifiScanButton));
            WifiScanButton = Resources.Firmware_WifiScanButton_Error;
            return;
        }

        var networks = response.Value!.Networks;
        foreach (var ssid in networks.OrderByDescending(network => network.Rssi).Select(network => network.Ssid)
                     .Where(ssid => !string.IsNullOrEmpty(ssid)))
        {
            AvailableWifiNetworks.Add(ssid);
        }

        StopButtonAnimation(nameof(WifiScanButton));
        WifiScanButton = string.Format(Resources.Firmware_WifiScanButton_Success, networks.Count);
        HasScanned = true;
    }

    [RelayCommand]
    private async Task SetDeviceMode()
    {
        if (_deviceModeSelectedItem is not ComboBoxItem comboBoxItem)
            return;

        var m = StringToMode(comboBoxItem.Tag!.ToString()!);

        StartButtonAnimation(Resources.Firmware_ModeSetButton_Setting, nameof(ModeSetButton));

        // TODO: add error handling in case command fails for whatever reason
        await TrySendCommandAsync(new FirmwareRequests.SetModeRequest(m), TimeSpan.FromSeconds(5));

        StopButtonAnimation(nameof(ModeSetButton));
        ModeSetButton = Resources.Firmware_ModeSetButton_Success;
        await Task.Delay(2000);
        ModeSetButton = Resources.Firmware_ModeSetButton_Default;
    }

    [RelayCommand]
    private async Task SendDeviceWifiCredentials()
    {
        StartButtonAnimation(Resources.Firmware_WifiSetButton_Setting, nameof(WifiSetButton));

        var res = await TrySendCommandAsync(new FirmwareRequests.SetWifiRequest(WifiSsid, WifiPassword),
            TimeSpan.FromSeconds(30));

        StopButtonAnimation(nameof(WifiSetButton));
        WifiSetButton = !res.IsSuccess
            ? Resources.Firmware_WifiSetButton_Error
            : Resources.Firmware_WifiSetButton_Success;
        await Task.Delay(2000);
        WifiSetButton = Resources.Firmware_WifiSetButton_Default;

        // By this point we should have a valid serial port, no need to do any error wrapping here
        //if (!string.IsNullOrEmpty(Mdns))
        //{
        //    _firmwareSessions[SelectedSerialPort!].SendCommand(new FirmwareRequests.SetMdns(Mdns), TimeSpan.FromSeconds(30));
        //}
    }

    [RelayCommand]
    private async Task FlashFirmware()
    {
        var port = SelectedSerialPort;
        if (string.IsNullOrEmpty(port) || SelectedFirmwareIndex < 0 ||
            RefreshSerialPortsCommand.IsRunning || _connecting) return;
        var candidateFirmwarePath = Path.Combine(_bundledFirmwarePath, AvailableFirmwareTypes[SelectedFirmwareIndex]);
        var firmware = File.Exists(candidateFirmwarePath) ? candidateFirmwarePath : CustomFirmwarePath;
        if (string.IsNullOrEmpty(firmware)) return;
        if (!_firmwareSessions.Remove(port, out var session) &&
            !_firmwareService.FindAvailableSerialPorts().Contains(port)) return;

        IsFlashing = true;
        IsValidDeviceSelected = false;
        try
        {
            if (session != null) await ReleaseSessionAsync(session);
            if (_disposed) return;
            await _firmwareService.UploadFirmwareAsync(port, firmware);
        }
        finally
        {
            IsFlashing = false;
        }

        if (_disposed) return;
        IsFinished = true;
        // The board may re-enumerate on a different port after reboot. Reopen on selection.
        await Task.Delay(5000);
        IsFinished = false;
    }

    private static FirmwareRequests.Mode StringToMode(string mode)
    {
        return mode switch
        {
            "auto" => FirmwareRequests.Mode.Auto,
            "wifi" => FirmwareRequests.Mode.Wifi,
            "uvc" => FirmwareRequests.Mode.UVC,
            _ => FirmwareRequests.Mode.Auto
        };
    }

    private async Task<FirmwareResponse<JsonDocument>> TrySendCommandAsync(IFirmwareRequest request, TimeSpan timeSpan)
    {
        try
        {
            if (_firmwareSessions.TryGetValue(SelectedSerialPort!, out var session))
            {
                return await session.SendCommandAsync(request, timeSpan);
            }
        }
        catch (Exception e)
        {
            _logger.LogError("Error while sending command {Exception}", e);
        }

        return await Task.FromResult(FirmwareResponse<JsonDocument>.Failure("Error while sending command."));
    }

    private Task ReleaseSessionsAsync()
    {
        var releases = _firmwareSessions.Values.Select(ReleaseSessionAsync).ToArray();
        _firmwareSessions.Clear();
        return Task.WhenAll(releases);
    }

    private async Task ReleaseSessionAsync(IFirmwareSession session)
    {
        using (session)
        {
            // Pause is a V1-only command. Discovery also opens V2 and unselected ports.
            if (!_paused.Remove(session)) return;
            try
            {
                await session.SendCommandAsync(new FirmwareRequests.SetPausedRequest(false),
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not resume the legacy tracker before closing its port");
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        // Stop all button animations
        foreach (var propertyName in _animationCancellationTokens.Keys.ToList())
        {
            StopButtonAnimation(propertyName);
        }

        _ = ReleaseSessionsAsync();
    }
}
