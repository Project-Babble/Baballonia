using System;
using System.Diagnostics;

namespace Baballonia.Tests.Services;

// Measure across worker threads, including native CPU work. The process-wide
// totals include the test harness, so run performance tests in isolation.
internal readonly record struct ProcessCost(TimeSpan Cpu, long Allocated)
{
    public static ProcessCost Snapshot() =>
        new(Environment.CpuUsage.TotalTime, GC.GetTotalAllocatedBytes(precise: true));

    public void Report(int samples)
    {
        var end = Snapshot();
        Console.WriteLine($"Process cost per sample: {(end.Cpu - Cpu).TotalMilliseconds / samples:F3} CPU ms, " +
                          $"{(end.Allocated - Allocated) / (double)samples:F0} managed bytes");
    }
}
