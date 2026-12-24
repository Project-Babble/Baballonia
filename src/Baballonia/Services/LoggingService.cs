using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;

namespace Baballonia.Services;

public class OutputPageLogger : ILogger
{
    private readonly string _categoryName;
    public static readonly ObservableCollection<string> FilteredLogs = new();
    public static readonly ObservableCollection<string> AllLogs = new();
    private readonly OutputLogQueue _queue;

    public OutputPageLogger(string categoryName, Dispatcher? queue)
        : this(categoryName, new OutputLogQueue(queue ?? Dispatcher.UIThread))
    {
    }

    internal OutputPageLogger(string categoryName, OutputLogQueue queue)
    {
        _categoryName = categoryName;
        _queue = queue;
    }

    public static string GetLogText()
    {
        var text = new StringBuilder();
        foreach (var line in AllLogs)
            text.Append(line).Append('\n');
        return text.ToString();
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => default!;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        // Do not retain exceptions or mutable logging state until the UI catches up.
        var line = $"[{_categoryName}] {logLevel}: {formatter(state, exception)}";
        _queue.Enqueue(line, logLevel >= LogLevel.Information);
    }
}

// One background dispatch per burst across all categories. Yield between batches
// so that a stream of device errors cannot starve input and rendering.
internal sealed class OutputLogQueue(Action<Action> post)
{
    private const int BatchSize = 128;
    private readonly Queue<(string Line, bool Visible)> _pending = new();
    private bool _scheduled;

    public OutputLogQueue(Dispatcher dispatcher)
        : this(action => dispatcher.Post(action, DispatcherPriority.Background))
    {
    }

    public void Enqueue(string line, bool visible)
    {
        lock (_pending)
        {
            _pending.Enqueue((line, visible));
            if (_scheduled) return;
            _scheduled = true;
        }
        post(Drain);
    }

    private void Drain()
    {
        try
        {
            for (var i = 0; i < BatchSize; i++)
            {
                (string Line, bool Visible) entry;
                lock (_pending)
                {
                    if (!_pending.TryDequeue(out entry)) break;
                }
                OutputPageLogger.AllLogs.Add(entry.Line);
                if (entry.Visible)
                    OutputPageLogger.FilteredLogs.Add(entry.Line);
            }
        }
        finally
        {
            bool more;
            lock (_pending)
                more = _scheduled = _pending.Count != 0;
            if (more) post(Drain);
        }
    }
}
