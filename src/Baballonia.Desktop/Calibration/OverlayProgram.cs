using Baballonia.Assets;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

public class OverlayProgram : IOverlayProgram
{
    private readonly ILogger<OverlayProgram> _logger;
    private readonly string _executablePath;
    private readonly object _gate = new();
    private Process? _process;
    private Task _exit = Task.CompletedTask;
    private bool _disposed;

    public OverlayProgram(ILogger<OverlayProgram> logger)
    {
        var isWindows = OperatingSystem.IsWindows();
        // The win-x64 package still contains the x64 overlay on an ARM host.
        var isArm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Armv6;
        var architectureIdentifier = isArm ? "arm64" : "x86_64";
        var overlayPath = Path.Combine(AppContext.BaseDirectory, "Calibration", isWindows ? "Windows" : "Linux",
            "Overlay");
        var overlay = Path.Combine(overlayPath,
            isWindows ? $"BabbleCalibration.{architectureIdentifier}.exe" : $"BabbleCalibration.{architectureIdentifier}");
        _executablePath = overlay;
        _logger = logger;
    }

    public bool CanStart()
    {
        if (File.Exists(_executablePath)) return true;
        _logger.LogError("Calibration overlay not found: {Path}", _executablePath);
        return false;
    }

    public void Start()
    {
        var xrMode = DetectXrMode();

        // Without a VR runtime the overlay falls back to a desktop debug window. Show it instead of
        // hiding it, otherwise the user gets no feedback at all while calibration waits on it.
        if (xrMode == XrMode.Debug)
            _logger.LogWarning("No VR runtime (SteamVR, Monado, WiVRn) detected; starting calibration overlay in desktop debug mode");

        var launchArgs = $"-l {Resources.Godot_Locale}" + xrMode switch
        {
            XrMode.Debug  => " --use-debug",
            XrMode.OpenVr => " --use-openvr",
            XrMode.OpenXr => " --xr-mode on",
            _ => throw new ArgumentOutOfRangeException()
        };

        var startInfo = new ProcessStartInfo
        {
            FileName = _executablePath,
            WindowStyle = xrMode == XrMode.Debug ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            Arguments = launchArgs
        };

        Start(startInfo);
    }

    private static XrMode DetectXrMode()
    {
        var processes = Process.GetProcesses();
        try
        {
            bool Running(string name) =>
                processes.Any(p => p.ProcessName.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (Running("vrserver")) return OperatingSystem.IsWindows() ? XrMode.OpenVr : XrMode.OpenXr;
            return Running("monado") || Running("wivrn-server") ? XrMode.OpenXr : XrMode.Debug;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    internal void Start(ProcessStartInfo startInfo)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Only stop the overlay this launcher owns. Another session can be
            // running a process with the same name, especially on a shared PC.
            StopCurrent();
            _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Overlay did not start.");
            _exit = ObserveExitAsync(_process);
        }
    }

    private async Task ObserveExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_process == process) _process = null;
                process.Dispose();
            }
        }
    }

    public Task WaitForExitAsync(CancellationToken ct = default)
    {
        // Cancelling an individual wait must not abandon the process handle.
        lock (_gate) return _exit.WaitAsync(ct);
    }

    private void StopCurrent()
    {
        if (_process == null) return;
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { } // Exited between HasExited and Kill.
        _process = null;
    }

    public void Stop()
    {
        lock (_gate) StopCurrent();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopCurrent();
        }
    }

    private enum XrMode
    {
        Debug,
        OpenVr,
        OpenXr
    }

}
