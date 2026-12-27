using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Baballonia.Services;

[ProviderAlias("Debug")]
public class LogFileProvider : ILoggerProvider
{
    private const int MaxLogs = 10;
    private const int ChannelCapacity = 4096;

    private readonly StreamWriter? _writer;
    private readonly Channel<string>? _channel;
    private readonly Task? _drainTask;
    private int _disposed;

    public LogFileProvider()
    {
        try
        {
            if (!Directory.Exists(Utils.UserAccessibleDataDirectory)) // Eat my ass windows
                Directory.CreateDirectory(Utils.UserAccessibleDataDirectory);

            var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var logFileName = $"baballonia_desktop.{timestamp}.log";
            var logPath = Path.Combine(Utils.UserAccessibleDataDirectory, logFileName);

            // Flush each batch to the OS for live readers without blocking callers on disk I/O.
            var file = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 65536);
            _writer = new StreamWriter(file);
            _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(ChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _drainTask = Task.Run(DrainLoopAsync);
            _ = Task.Run(() => CleanupOldLogFiles(logFileName));
        }
        catch
        {
            // If we can't create the log file (e.g. OneDrive Documents folder
            // is unavailable), continue without file logging rather than
            // crashing the entire application. CreateLogger will return
            // NullLogger.Instance when _channel is null.
            _writer?.Dispose();
            _writer = null;
            _channel = null;
            _drainTask = null;
        }
    }

    private async Task DrainLoopAsync()
    {
        var reader = _channel!.Reader;
        var writer = _writer!;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                var wroteAny = false;
                while (reader.TryRead(out var line))
                {
                    writer.Write(line);
                    wroteAny = true;
                }

                if (wroteAny)
                    writer.Flush();
            }
        }
        catch
        {
            // Ignore errors on background log flushing (e.g. sandboxing or disk full)
        }
    }

    private static void CleanupOldLogFiles(string currentLogFileName)
    {
        try
        {
            var logFiles = Directory.GetFiles(Utils.UserAccessibleDataDirectory, "baballonia_desktop.*.log")
                .Select(file => new FileInfo(file))
                .Where(fi => !string.Equals(fi.Name, currentLogFileName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(fi => fi.CreationTimeUtc)
                .ToList();

            if (logFiles.Count >= MaxLogs)
            {
                var filesToDelete = logFiles.Skip(MaxLogs - 1);
                foreach (var fileInfo in filesToDelete)
                {
                    try
                    {
                        File.Delete(fileInfo.FullName);
                    }
                    catch
                    {
                        // Ignore errors when deleting old log files
                    }
                }
            }
        }
        catch
        {
            // Ignore errors during cleanup
        }
    }

    private readonly ConcurrentDictionary<string, LogFileLogger> _loggers =
        new(StringComparer.OrdinalIgnoreCase);

    public ILogger CreateLogger(string categoryName)
    {
        if (_channel != null)
        {
            return _loggers.GetOrAdd(categoryName, static (name, writer) => new LogFileLogger(name, writer), _channel.Writer);
        }

        return NullLogger.Instance;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _loggers.Clear();
        _channel?.Writer.TryComplete();
        try
        {
            _drainTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignore shutdown wait errors
        }

        try
        {
            _writer?.Dispose();
        }
        catch
        {
            // Ignore errors when closing log file
        }
    }
}
