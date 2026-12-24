using Baballonia.Services.Inference.Enums;
using OpenCvSharp;
using System;
using System.Threading;

namespace Baballonia.Services.Inference;

public interface IVideoSource : IDisposable
{
    bool Start();
    bool Stop();
    Mat? GetFrame(ColorType? color = null);

    /// <summary>
    /// Borrowed handles for waiting on fresh frames. Treat the array as read-only.
    /// A source without notifications returns an empty array and requires polling.
    /// </summary>
    WaitHandle[] GetFrameWaitHandles() => [];
}
