using System;
using System.Collections.Generic;
using System.IO;
using Baballonia.Services;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Services;

[TestClass, DoNotParallelize]
public class LoggingPerformanceTests
{
    [TestMethod]
    public void FileLevelRefreshesAfterSettingsChangeAndRecoversFromInvalidJson()
    {
        var path = Path.GetTempFileName();
        try
        {
            var levels = new LogLevelCache(path);
            File.WriteAllText(path, """{"AppSettings_LogLevel":"warning"}""");
            Assert.AreEqual(LogLevel.Warning, levels.Get(0));
            var stamp = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, """{"AppSettings_LogLevel":"Error"}""");
            File.SetLastWriteTimeUtc(path, stamp.AddMinutes(1));
            Assert.AreEqual(LogLevel.Warning, levels.Get(999));
            Assert.AreEqual(LogLevel.Error, levels.Get(1000));

            File.WriteAllText(path, "{");
            File.SetLastWriteTimeUtc(path, stamp.AddMinutes(2));
            Assert.AreEqual(LogLevel.Error, levels.Get(2000));
            File.WriteAllText(path, "{}");
            File.SetLastWriteTimeUtc(path, stamp.AddMinutes(2));
            Assert.AreEqual(LogLevel.Debug, levels.Get(3000));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void OutputBurstFormatsOnceAndDeliversEveryLineInOrderAcrossBatches()
    {
        var jobs = new Queue<Action>();
        var queue = new OutputLogQueue(jobs.Enqueue);
        var logger = new OutputPageLogger("camera", queue);
        var all = OutputPageLogger.AllLogs;
        var visible = OutputPageLogger.FilteredLogs;
        var start = all.Count;
        var visibleStart = visible.Count;
        var formats = 0;
        try
        {
            for (var i = 0; i < 300; i++)
            {
                logger.Log(i % 2 == 0 ? LogLevel.Debug : LogLevel.Information, default, i, null,
                    (n, _) => { formats++; return n.ToString(); });
            }
            Assert.AreEqual(1, jobs.Count);
            jobs.Dequeue()();
            Assert.AreEqual(1, jobs.Count);
            while (jobs.TryDequeue(out var job)) job();

            Assert.AreEqual(300, formats);
            Assert.AreEqual(start + 300, all.Count);
            Assert.AreEqual(visibleStart + 150, visible.Count);
            for (var i = 0; i < 150; i++)
            {
                Assert.AreEqual($"[camera] Debug: {2 * i}", all[start + 2 * i]);
                Assert.AreSame(all[start + 2 * i + 1], visible[visibleStart + i]);
            }
            StringAssert.EndsWith(OutputPageLogger.GetLogText(),
                "[camera] Debug: 298\n[camera] Information: 299\n");
        }
        finally
        {
            while (all.Count > start) all.RemoveAt(all.Count - 1);
            while (visible.Count > visibleStart) visible.RemoveAt(visible.Count - 1);
        }
    }
}
