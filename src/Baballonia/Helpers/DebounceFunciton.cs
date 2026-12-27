using System;
using System.Threading;
using Timer = System.Timers.Timer;

namespace Baballonia.Helpers;

public class DebounceFunction : IDisposable
{
    private readonly Timer _timer;
    private readonly Action _action;
    private int _disposed;

    public DebounceFunction(Action action, int debounceMilliseconds = 5000)
    {
        _action = action;
        _timer = new Timer(debounceMilliseconds);
        _timer.AutoReset = false;
        _timer.Elapsed += (_, _) => _action();
    }

    public void Call()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            _timer.Stop();
            _timer.Start();
        }
        catch (ObjectDisposedException)
        {
            // Ignore calls racing with disposal.
        }
    }

    public void Force()
    {
        Cancel();
        _action();
    }

    public void Cancel()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            _timer.Stop();
        }
        catch (ObjectDisposedException)
        {
            // Ignore calls racing with disposal.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _timer.Stop();
        _timer.Dispose();
    }
}
