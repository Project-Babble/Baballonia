using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Models;
using Microsoft.Extensions.Hosting;
using OscCore;
using System;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services;

/// <summary>
/// External VRCFT modules can start before or after the app. Repeat the selected claims
/// inside the module's ten-second startup window, even when no cameras are running.
/// Older modules read BabbleConfig.json on startup and ignore this OSC address.
/// </summary>
public sealed class ExternalModuleInitializer(
    ILocalSettingsService settings, IOscTarget target, VrcftModuleSendService sender,
    string? modulesDirectory = null) : BackgroundService
{
    private const string ModeKey = "Apps_ExternalModuleMode";
    private static readonly JsonSerializerOptions WriteIndentedOptions = new() { WriteIndented = true };

    private sealed record CachedModule(
        ModuleConfig Config,
        IPEndPoint? LoopbackEndPoint,
        byte[][]? InitializePacket);

    private readonly string _directory = modulesDirectory ?? Utils.VrcftLibsDirectory;
    private readonly LocalSettingsService? _localSettings = settings as LocalSettingsService;
    private readonly object _gate = new();
    private volatile CachedModule? _module;
    private long _cachedOutputModeRevision = -1;
    private OutputMode _cachedOutputMode;

    private OutputMode GetOutputMode()
    {
        if (_localSettings is null)
            return OutputModeSettings.Read(settings);

        var revision = _localSettings.Revision;
        if (revision == _cachedOutputModeRevision)
            return _cachedOutputMode;

        var mode = OutputModeSettings.Read(settings);
        _cachedOutputMode = mode;
        _cachedOutputModeRevision = revision;
        return mode;
    }

    private static CachedModule CreateCachedModule(ModuleConfig config)
    {
        if (IPAddress.TryParse(config.Host, out var host) && IPAddress.IsLoopback(host))
        {
            var endpoint = new IPEndPoint(host, config.Port);
            var packet = new[] { new OscMessage("/vrcft/initialize", config.IsEyeSupported, config.IsFaceSupported).ToByteArray() };
            return new CachedModule(config, endpoint, packet);
        }

        return new CachedModule(config, null, null);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Utils.IsSupportedDesktopOS) return;

        Refresh(out _);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            var cached = _module;
            if (cached is { LoopbackEndPoint: { } endpoint, InitializePacket: { } packet } &&
                GetOutputMode() == OutputMode.OtherApps &&
                cached.Config.Port == target.OutPort && cached.Config.Port != target.InPort &&
                (string.Equals(target.DestinationAddress, cached.Config.Host, StringComparison.Ordinal) ||
                 (IPAddress.TryParse(target.DestinationAddress, out var targetAddress) && targetAddress.Equals(endpoint.Address))))
            {
                await sender.SendPackets(packet, stoppingToken);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Reread on explicit changes so a stale page cannot overwrite other settings.
    public ModuleConfig? Refresh(out string? error, (bool Eye, bool Face)? mode = null)
    {
        lock (_gate)
        {
            _module = null;
            error = null;
            try
            {
                if (!Directory.Exists(_directory))
                {
                    error = Resources.RouteMissing;
                    return null;
                }

                string? configPath = null;
                var configCount = 0;
                var dllCount = 0;
                foreach (var file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(file);
                    if (name.Equals("BabbleConfig.json", StringComparison.OrdinalIgnoreCase))
                    {
                        configPath = file;
                        if (++configCount > 1)
                        {
                            error = Resources.RouteDuplicate;
                            return null;
                        }
                    }
                    else if (name.Equals("VRCFaceTracking.Baballonia.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        dllCount++;
                    }
                }

                if (configCount == 0)
                {
                    // Some v4 distributions ship just the DLL. Never create a legacy file.
                    if (dllCount != 1)
                    {
                        error = dllCount == 0 ? Resources.RouteMissing : Resources.RouteDuplicate;
                        return null;
                    }
                    var saved = settings.ReadSetting<ModuleConfig?>(ModeKey);
                    var config = new ModuleConfig("127.0.0.1", 8888, mode?.Eye ?? saved?.IsEyeSupported ?? false,
                        mode?.Face ?? saved?.IsFaceSupported ?? true);
                    if (mode.HasValue) settings.SaveSetting(ModeKey, config);
                    _module = CreateCachedModule(config);
                    return config;
                }

                var path = configPath!;
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject json ||
                    json["Host"] is not JsonValue hostNode || !hostNode.TryGetValue<string>(out var host) ||
                    !IPAddress.TryParse(host, out _) ||
                    json["Port"] is not JsonValue portNode || !portNode.TryGetValue<int>(out var port) ||
                    port is < 1 or > 65535 ||
                    json["IsEyeSupported"] is not JsonValue eyeNode || !eyeNode.TryGetValue<bool>(out var eye) ||
                    json["IsFaceSupported"] is not JsonValue faceNode || !faceNode.TryGetValue<bool>(out var face))
                    throw new JsonException();

                if (mode.HasValue)
                {
                    (eye, face) = mode.Value;
                    json["IsEyeSupported"] = eye;
                    json["IsFaceSupported"] = face;
                    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, json.ToJsonString(WriteIndentedOptions));
                        File.Move(temp, path, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(temp)) File.Delete(temp);
                    }
                }

                var updated = new ModuleConfig(host, port, eye, face);
                _module = CreateCachedModule(updated);
                return updated;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                error = Resources.RouteInvalid;
                return null;
            }
        }
    }
}
