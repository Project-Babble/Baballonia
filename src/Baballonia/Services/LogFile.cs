using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Baballonia.Services;

// Logging is configured before LocalSettingsService exists. Share one settings
// check across all categories, even when a device is reporting errors rapidly.
internal sealed class LogLevelCache(string settingsPath)
{
    private readonly Lock _gate = new();
    private long _nextCheck;
    private DateTime _lastWriteUtc;
    private LogLevel _minimum = LogLevel.Debug;

    public LogLevel Get(long now)
    {
        lock (_gate)
        {
            if (now < _nextCheck)
                return _minimum;

            _nextCheck = now + 1000;
            try
            {
                var settings = new FileInfo(settingsPath);
                if (!settings.Exists)
                {
                    _lastWriteUtc = default;
                    return _minimum = LogLevel.Debug;
                }

                if (_lastWriteUtc == settings.LastWriteTimeUtc)
                    return _minimum;

                using var json = JsonDocument.Parse(File.ReadAllText(settingsPath));
                _minimum = json.RootElement.TryGetProperty("AppSettings_LogLevel", out var value) &&
                           Enum.TryParse<LogLevel>(value.GetString(), true, out var level)
                    ? level : LogLevel.Debug;
                _lastWriteUtc = settings.LastWriteTimeUtc;
            }
            catch
            {
                // Keep the previous setting on a transient read error and retry next time.
            }
            return _minimum;
        }
    }
}

public class LogFileLogger(string categoryName, StreamWriter file) : ILogger
{
    private static readonly LogLevelCache Levels = new(
        Path.Combine(Utils.PersistentDataDirectory, "ApplicationData", "LocalSettings.json"));

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => default!;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= GetMinimumLogLevel();

    public static LogLevel GetMinimumLogLevel() => Levels.Get(Environment.TickCount64);

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;

        try
        {
            var line = $"[{categoryName}][{DateTime.Now}] {logLevel}: {formatter(state, exception)}\n";
            lock (file)
            {
                file.Write(line);
                file.Flush();
            }
        }
        catch
        {
            // Ignore cus sandboxing causes a lot of issues here
        }
    }
}
