using Baballonia.Assets;
using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Models;
using Microsoft.Extensions.Hosting;
using OscCore;
using System;
using System.IO;
using System.Linq;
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
    private readonly string _directory = modulesDirectory ?? Utils.VrcftLibsDirectory;
    private readonly object _gate = new();
    private volatile ModuleConfig? _module;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Utils.IsSupportedDesktopOS) return;

        Refresh(out _);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            var module = _module;
            if (module != null && OutputModeSettings.Read(settings) == OutputMode.OtherApps &&
                module.Port == target.OutPort && module.Port != target.InPort &&
                IPAddress.TryParse(module.Host, out var host) && IPAddress.IsLoopback(host))
            {
                var message = new OscMessage("/vrcft/initialize", module.IsEyeSupported, module.IsFaceSupported);
                await sender.Send(message, stoppingToken, new IPEndPoint(host, module.Port));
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
                var paths = Directory.EnumerateFiles(_directory, "BabbleConfig.json",
                    SearchOption.AllDirectories).Take(2).ToArray();
                if (paths.Length > 1)
                {
                    error = Resources.RouteDuplicate;
                    return null;
                }
                if (paths.Length == 0)
                {
                    // Some v4 distributions ship just the DLL. Never create a legacy file.
                    var count = Directory.EnumerateFiles(_directory, "VRCFaceTracking.Baballonia.dll",
                        SearchOption.AllDirectories).Take(2).Count();
                    if (count != 1)
                    {
                        error = count == 0 ? Resources.RouteMissing : Resources.RouteDuplicate;
                        return null;
                    }
                    var saved = settings.ReadSetting<ModuleConfig?>(ModeKey);
                    _module = new ModuleConfig("127.0.0.1", 8888, mode?.Eye ?? saved?.IsEyeSupported ?? false,
                        mode?.Face ?? saved?.IsFaceSupported ?? true);
                    if (mode.HasValue) settings.SaveSetting(ModeKey, _module);
                    return _module;
                }

                var path = paths[0];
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
                        File.WriteAllText(temp, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                        File.Move(temp, path, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(temp)) File.Delete(temp);
                    }
                }
                return _module = new ModuleConfig(host, port, eye, face);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                error = Resources.RouteInvalid;
                return null;
            }
        }
    }
}
