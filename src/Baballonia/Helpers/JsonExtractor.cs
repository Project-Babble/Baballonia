using System;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Baballonia.Helpers
{
    public class JsonExtractor
    {
        private readonly StringBuilder _buffer = new();
        private int _lastScannedIndex;
        private bool _needsScan;

        public JsonDocument ReadUntilValidJson(Func<string> readLineFunction, TimeSpan timeout)
        {
            var startTicks = Stopwatch.GetTimestamp();
            while (true)
            {
                if (Stopwatch.GetElapsedTime(startTicks) > timeout)
                    throw new TimeoutException("Timeout reached");

                if (_buffer.Length > 0 && _needsScan)
                {
                    var content = _buffer.ToString();

                    var start = -1;
                    var braceDepth = 0;

                    for (var i = _lastScannedIndex; i < content.Length; i++)
                    {
                        if (content[i] == '{')
                        {
                            if (braceDepth == 0)
                                start = i;
                            braceDepth++;
                        }
                        else if (content[i] == '}')
                        {
                            braceDepth--;
                            if (braceDepth != 0 || start == -1) continue;

                            var length = i - start + 1;
                            var candidateStr = content.Substring(start, length);

                            var candidate = TryParseJson(candidateStr);
                            if (candidate == null) continue;

                            _buffer.Remove(0, i + 1);
                            _lastScannedIndex = 0;
                            _needsScan = _buffer.Length > 0;
                            return candidate;
                        }
                    }

                    _lastScannedIndex = Math.Max(0, content.Length - 1);
                    _needsScan = false;
                }

                // Only read if buffer was processed and still no JSON
                var line = readLineFunction();
                if (string.IsNullOrWhiteSpace(line))
                {
                    var remaining = timeout - Stopwatch.GetElapsedTime(startTicks);
                    if (remaining <= TimeSpan.Zero)
                        throw new TimeoutException("Timeout reached");

                    var sleepMs = remaining.TotalMilliseconds < 5
                        ? Math.Max(1, (int)remaining.TotalMilliseconds)
                        : 5;
                    Thread.Sleep(sleepMs);
                    continue;
                }

                _buffer.Append(line);
                _lastScannedIndex = 0;
                _needsScan = true;
            }
        }

        private static JsonDocument? TryParseJson(string input)
        {
            try
            {
                return JsonDocument.Parse(input);
            }
            catch
            {
                return null;
            }
        }
    }
}
