using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using OverlaySDK.Packets;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

public partial class TrainerService(ILogger<TrainerService> logger) : ITrainerService
{
    private readonly object _lock = new();

    private Process? _trainerProcess;
    private Task _completion = Task.CompletedTask;
    public event Action<TrainerProgressReportPacket>? OnProgress;

    [GeneratedRegex(@"Batch\s+(\d+)/(\d+),\s+Loss:\s+([0-9.eE+-]+)")]
    private static partial Regex ParseBatchRegex();
    internal TrainerProgressReportPacket? ParseBatch(string line)
    {
        if (!line.Contains("Batch", StringComparison.Ordinal))
            return null;

        var match = ParseBatchRegex().Match(line);
        if (!match.Success)
            return null;
        logger.LogDebug("{TrainerOutput}", line);

        var currentBatch = int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
        var totalBatches = int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
        var loss = double.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);

        return new TrainerProgressReportPacket("Batch", currentBatch, totalBatches, loss);
    }
    [GeneratedRegex(@"===\s*Epoch\s+(\d+)/(\d+)\s*===")]
    private static partial Regex ParseEpochStartRegex();
    [GeneratedRegex(@"Epoch\s+(\d+)/(\d+)\s+completed\s+in\s+([\d.]+)s\.\s+Average\s+loss:\s+([\d.eE+-]+)")]
    private static partial Regex ParseEpochRegex();
    internal TrainerProgressReportPacket? ParseEpoch(string line)
    {
        if (!line.Contains("Epoch", StringComparison.Ordinal))
            return null;

        var match = ParseEpochRegex().Match(line);
        if (match.Success)
        {
            logger.LogDebug("{TrainerOutput}", line);

            var currentEpoch = int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            var totalEpochs = int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
            var loss = double.Parse(match.Groups[4].ValueSpan, CultureInfo.InvariantCulture);

            return new TrainerProgressReportPacket("Epoch", currentEpoch, totalEpochs, loss);
        }

        // BabbleTrainer 1.5.2 prints "=== Epoch 1/1 ===" at startup and only emits the
        // completed line at the very end; emit the header so the overlay shows the current epoch immediately.
        var startMatch = ParseEpochStartRegex().Match(line);
        if (!startMatch.Success)
            return null;

        logger.LogDebug("{TrainerOutput}", line);

        var startedEpoch = int.Parse(startMatch.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
        var startedTotalEpochs = int.Parse(startMatch.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
        return new TrainerProgressReportPacket("Epoch", startedEpoch, startedTotalEpochs, 0);
    }

    internal TrainerProgressReportPacket? ParseProgressLine(string line) =>
        ParseBatch(line) ?? ParseEpoch(line);

    private async Task ObserveAsync(Process process, CancellationToken ct)
    {
        try
        {
            // Tie cancellation to this launch, even if the caller waits later.
            await using var registration = ct.Register(() => Stop(process));
            // A disconnected overlay can throw while receiving progress. Keep that
            // exception on the calibration task, off Process.OutputDataReceived.
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                var progress = ParseBatch(line) ?? ParseEpoch(line);
                if (progress != null)
                    OnProgress?.Invoke(progress);
                else
                    logger.LogDebug("{TrainerOutput}", line);
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Trainer exited with code {process.ExitCode}.");
        }
        finally
        {
            lock (_lock)
            {
                _trainerProcess = null;
                using (process)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
            }
        }
    }

    public void RunTraining(string usercalbinPath, string outputfilePath, CancellationToken ct = default)
    {
        if (!File.Exists(usercalbinPath))
            throw new FileNotFoundException(usercalbinPath + " not found");

        var isWindows = OperatingSystem.IsWindows();
        var basePath = Path.Combine(AppContext.BaseDirectory, "Calibration", isWindows ? "Windows" : "Linux", "Trainer");
        var trainerPath = Path.Combine(basePath, isWindows ? $"BabbleTrainer.exe" : $"BabbleTrainer");
        if (!File.Exists(trainerPath))
            throw new FileNotFoundException(trainerPath + " not found");

        var startInfo = new ProcessStartInfo
        {
            FileName = trainerPath,
            ArgumentList = { usercalbinPath, outputfilePath },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            WorkingDirectory = basePath,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        var cache = Path.Combine(basePath, "hub");
        if (Directory.Exists(cache))
        {
            startInfo.Environment["HF_HUB_CACHE"] = cache;
            startInfo.Environment["HF_HUB_OFFLINE"] = "1";
        }
        Start(startInfo, ct);
    }

    internal void Start(ProcessStartInfo startInfo, CancellationToken ct = default)
    {
        lock (_lock)
        {
            ct.ThrowIfCancellationRequested();
            if (_trainerProcess != null)
                throw new InvalidOperationException("Training process already running");

            // Only publish a successfully started process. A failed launch must
            // leave the singleton usable for retry and safe to dispose.
            _trainerProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("Trainer did not start.");
            try
            {
                _trainerProcess.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch
            {
                // Process may have already exited or platform may not allow priority adjustment.
            }
            _completion = ObserveAsync(_trainerProcess, ct);
        }
    }

    public Task WaitAsync()
    {
        lock (_lock)
            return _completion;
    }

    private void Stop(Process? process)
    {
        lock (_lock)
        {
            if (process != null && process == _trainerProcess && !process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    public void Dispose() => Stop(_trainerProcess);
}
