using Baballonia.LibV4L2Capture.V4L2;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.LibV4L2Capture;

public sealed class LibV4L2Capture(string source, ILogger<LibV4L2Capture> logger) : Capture(source, logger)
{
    private readonly object _lifecycle = new();
    private Thread? _reader;
    private volatile bool _stopRequested;

    public override Task<bool> StartCapture()
    {
        lock (_lifecycle)
        {
            if (IsDisposed) return Task.FromResult(false);
            if (_reader?.IsAlive == true) return Task.FromResult(IsReady);
            _stopRequested = false;
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _reader = new Thread(() => ReadFrames(opened)) { IsBackground = true, Name = "V4L2 capture" };
            _reader.Start();
            return opened.Task;
        }
    }

    private void ReadFrames(TaskCompletionSource<bool> opened)
    {
        Mat? pendingFrame = null;
        try
        {
            using var device = Device.Connect(Source);
            if (device == null || _stopRequested) return;
            device.StartCapture();
            var pix = device.CurrentFormat.pix;
            var isMjpeg = pix.pixelformat == v4l2_pix_fmt.V4L2_PIX_FMT_MJPEG;
            var width = checked((int)pix.width);
            var height = checked((int)pix.height);
            var stride = Math.Max(pix.bytesperline, pix.width * 2L);
            var minLength = stride * pix.height;

            unsafe void Decode(IntPtr data, int length)
            {
                Mat frame;
                if (isMjpeg)
                {
                    frame = Cv2.ImDecode(new ReadOnlySpan<byte>((void*)data, length), ImreadModes.Grayscale);
                }
                else
                {
                    if (length < minLength) return;
                    frame = ExtractYuyvGray(data, width, height, stride);
                }

                if (frame.Empty())
                {
                    frame.Dispose();
                }
                else
                {
                    pendingFrame?.Dispose();
                    pendingFrame = frame;
                }
            }

            IsReady = true;
            opened.TrySetResult(true);
            Action<IntPtr, int> process = Decode;
            while (!_stopRequested)
            {
                device.ReadLatestFrame(process, 100);
                if (pendingFrame is { } frame)
                {
                    pendingFrame = null;
                    if (_stopRequested) frame.Dispose();
                    else SetRawMat(frame);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "V4L2 capture failed");
        }
        finally
        {
            pendingFrame?.Dispose();
            IsReady = false;
            ClearRawMat();
            opened.TrySetResult(false);
        }
    }

    private static unsafe Mat ExtractYuyvGray(IntPtr data, int width, int height, long stride)
    {
        var frame = new Mat(height, width, MatType.CV_8UC1);
        var srcBase = (byte*)data;
        var dstBase = (byte*)frame.Data;
        var dstStep = frame.Step();

        for (var row = 0; row < height; row++)
        {
            ExtractEvenBytes(srcBase + (row * stride), dstBase + (row * dstStep), width);
        }

        return frame;
    }

    private static unsafe void ExtractEvenBytes(byte* src, byte* dst, int count)
    {
        var x = 0;
        if (Avx2.IsSupported)
        {
            var mask = Vector256.Create((ushort)0x00FF);
            for (; x + 32 <= count; x += 32)
            {
                var s = src + (x * 2);
                var lo0 = Avx2.And(Avx.LoadVector256(s).AsUInt16(), mask).AsInt16();
                var lo1 = Avx2.And(Avx.LoadVector256(s + 32).AsUInt16(), mask).AsInt16();
                var packed = Avx2.PackUnsignedSaturate(lo0, lo1);
                var ordered = Avx2.Permute4x64(packed.AsUInt64(), 0b11_01_10_00).AsByte();
                Avx.Store(dst + x, ordered);
            }
        }

        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            for (; x + 16 <= count; x += 16)
            {
                var s = src + (x * 2);
                var v0 = Vector128.Load(s).AsUInt16();
                var v1 = Vector128.Load(s + 16).AsUInt16();
                Vector128.Narrow(v0, v1).Store(dst + x);
            }
        }

        for (; x < count; x++)
        {
            dst[x] = src[x * 2];
        }
    }

    public override Task<bool> StopCapture()
    {
        lock (_lifecycle)
        {
            _stopRequested = true;
            IsReady = false;
            return Task.FromResult(_reader == null || _reader.Join(250));
        }
    }

    public override void Dispose()
    {
        if (!_stopRequested) StopCapture();
        base.Dispose();
    }
}
