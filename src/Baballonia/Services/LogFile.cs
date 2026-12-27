using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;

namespace Baballonia.Services;

// Logging is configured before LocalSettingsService exists. Share one settings
// check across all categories, even when a device is reporting errors rapidly.
internal sealed class LogLevelCache(string settingsPath)
{
    private readonly Lock _gate = new();
    private long _nextCheck;
    private DateTime _lastWriteUtc;
    private int _minimum = (int)LogLevel.Debug;

    public LogLevel Get(long now)
    {
        if (now < Volatile.Read(ref _nextCheck))
            return (LogLevel)Volatile.Read(ref _minimum);

        lock (_gate)
        {
            if (now < _nextCheck)
                return (LogLevel)_minimum;

            try
            {
                var settings = new FileInfo(settingsPath);
                if (!settings.Exists)
                {
                    _lastWriteUtc = default;
                    Volatile.Write(ref _minimum, (int)LogLevel.Debug);
                }
                else if (_lastWriteUtc != settings.LastWriteTimeUtc)
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(settingsPath));
                    var parsed = json.RootElement.TryGetProperty("AppSettings_LogLevel", out var value) &&
                                 Enum.TryParse<LogLevel>(value.GetString(), true, out var level)
                        ? level
                        : LogLevel.Debug;
                    Volatile.Write(ref _minimum, (int)parsed);
                    _lastWriteUtc = settings.LastWriteTimeUtc;
                }
            }
            catch
            {
                // Keep the previous setting on a transient read error and retry next time.
            }

            Volatile.Write(ref _nextCheck, now + 1000);
            return (LogLevel)_minimum;
        }
    }
}

public class LogFileLogger : ILogger
{
    private static readonly LogLevelCache Levels = new(
        Path.Combine(Utils.PersistentDataDirectory, "ApplicationData", "LocalSettings.json"));

    private readonly string _categoryName;
    private readonly StreamWriter? _file;
    private readonly ChannelWriter<string>? _channelWriter;

    public LogFileLogger(string categoryName, StreamWriter file)
    {
        _categoryName = categoryName;
        _file = file;
    }

    internal LogFileLogger(string categoryName, ChannelWriter<string> channelWriter)
    {
        _categoryName = categoryName;
        _channelWriter = channelWriter;
    }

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
            var line = $"[{_categoryName}][{DateTime.Now}] {logLevel}: {formatter(state, exception)}\n";
            if (_channelWriter is not null)
            {
                _channelWriter.TryWrite(line);
            }
            else if (_file is not null)
            {
                lock (_file)
                {
                    _file.Write(line);
                    _file.Flush();
                }
            }
        }
        catch
        {
            // Ignore cus sandboxing causes a lot of issues here
        }
    }
}
