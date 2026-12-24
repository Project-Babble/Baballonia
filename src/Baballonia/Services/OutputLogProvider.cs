using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;

namespace Baballonia.Services;

public sealed class OutputLogProvider : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, OutputPageLogger> _loggers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly OutputLogQueue _queue;

    public OutputLogProvider(Dispatcher dispatcher)
    {
        _queue = new OutputLogQueue(dispatcher);
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, static (name, queue) => new OutputPageLogger(name, queue), _queue);

    public void Dispose() => _loggers.Clear();
}
