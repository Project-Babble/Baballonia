using Microsoft.Extensions.Logging;
using System;
using System.IO;
using Valve.VR;

namespace Baballonia.Services;

public class OpenVRService
{
    private const string ApplicationKey = "projectbabble.Baballonia";
    private static readonly object RuntimeLock = new();
    private readonly ILogger<OpenVRService> _logger;
    private readonly Runtime _runtime;
    private bool _manifestRegistered;

    public OpenVRService(ILogger<OpenVRService> logger) : this(logger, new Runtime()) { }

    internal OpenVRService(ILogger<OpenVRService> logger, Runtime runtime)
    {
        _logger = logger;
        _runtime = runtime;
    }

    internal class Runtime
    {
        internal virtual EVRInitError Init()
        {
            var error = EVRInitError.None;
            OpenVR.Init(ref error, EVRApplicationType.VRApplication_Background);
            return error;
        }

        internal virtual void Shutdown() => OpenVR.Shutdown();
        internal virtual EVRApplicationError Register() =>
            OpenVR.Applications.AddApplicationManifest(Path.Combine(AppContext.BaseDirectory, "manifest.vrmanifest"), false);
        internal virtual bool GetAutoLaunch() => OpenVR.Applications.GetApplicationAutoLaunch(ApplicationKey);
        internal virtual EVRApplicationError SetAutoLaunch(bool value) =>
            OpenVR.Applications.SetApplicationAutoLaunch(ApplicationKey, value);
    }

    // OpenVR owns process-wide interface pointers. Serialize activation and settings
    // operations and release the native client between them. The manifest is persistent.
    private bool WithRuntime(Func<bool> operation)
    {
        lock (RuntimeLock)
        {
            var error = _runtime.Init();
            if (error != EVRInitError.None)
            {
                _manifestRegistered = false;
                _logger.LogWarning("Failed to initialize SteamVR AutoStart: {Error}", error);
                return false;
            }

            try { return operation(); }
            finally { _runtime.Shutdown(); }
        }
    }

    private bool RegisterManifest()
    {
        var result = _runtime.Register();
        _manifestRegistered = result == EVRApplicationError.None;
        if (_manifestRegistered)
            _logger.LogInformation("Successfully added to SteamVR startup apps");
        else
            _logger.LogWarning("Failed to register vrmanifest: {Error}", result);
        return _manifestRegistered;
    }

    public bool AutoStart() => WithRuntime(RegisterManifest);

    public void CheckIfReadyIfIsnt()
    {
        lock (RuntimeLock)
        {
            if (_manifestRegistered) return;
            try { AutoStart(); }
            catch (Exception e) { _logger.LogWarning(e, "SteamVR AutoStart unavailable"); }
        }
    }

    public bool SteamvrAutoStart
    {
        get
        {
            lock (RuntimeLock)
                return _manifestRegistered && WithRuntime(_runtime.GetAutoLaunch);
        }
        set => WithRuntime(() =>
        {
            if (!_manifestRegistered && !RegisterManifest()) return false;
            var result = _runtime.SetAutoLaunch(value);
            if (result != EVRApplicationError.None)
                _logger.LogError("Failed to set SteamVR Auto Start: {Error}", result);
            return result == EVRApplicationError.None;
        });
    }
}
