using Baballonia.CaptureBin.IO;
using OpenCvSharp;
using OverlaySDK.Packets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Baballonia.Desktop.Calibration;

internal static class EyeCaptureFile
{
    public static readonly TimeSpan CameraTimeout = TimeSpan.FromSeconds(3);
    internal static readonly int[] JpegParams = [(int)ImwriteFlags.JpegQuality, 85];

    public static void SaveCapture(string path, List<Frame> frames, ulong lastCameraFrame)
    {
        // A camera can stop after the first sample, particularly during the
        // final blink step. Don't train on a disconnected, partial capture.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (frames.Count == 0 || now - (long)lastCameraFrame > CameraTimeout.TotalMilliseconds)
            throw new InvalidDataException(Assets.Resources.Home_Face_Capture_Camera_Not_Running);
        Save(path, frames);
    }

    // Gaze-only and blink-only calibration reuse an earlier capture. Keep the
    // previous file intact until the replacement has been written successfully.
    public static void Save(string path, IEnumerable<Frame> frames)
    {
        var destination = Path.Combine(Utils.ModelDataDirectory, path);
        var temporary = destination + "." + Path.GetRandomFileName();
        try
        {
            CaptureBin.IO.CaptureBin.WriteAll(temporary, frames);
            if (new FileInfo(temporary).Length == 0)
                throw new InvalidDataException(Assets.Resources.Home_Face_Capture_Camera_Not_Running);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public static void Save(string path, Action<Stream> write)
    {
        var destination = Path.Combine(Utils.ModelDataDirectory, path);
        var temporary = destination + "." + Path.GetRandomFileName();
        try
        {
            Directory.CreateDirectory(Directory.GetParent(temporary)!.ToString());
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                       256 * 1024, FileOptions.SequentialScan))
            {
                write(stream);
            }
            if (new FileInfo(temporary).Length == 0)
                throw new InvalidDataException(Assets.Resources.Home_Face_Capture_Camera_Not_Running);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}

public class PositionalBinCollector(uint headerFlags)
{
    private readonly object _lock = new();
    private readonly List<Frame> _frames = new();
    // The overlay deliberately withholds gaze labels when the headset is still.
    // Camera activity must include the frames omitted from the training set.
    private ulong _lastCameraFrame;
    internal void OnCameraFrame() => Volatile.Write(ref _lastCameraFrame, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private HmdPositionalDataPacket? _latestPosData;

    public void UpdatePositionalData(HmdPositionalDataPacket posData)
    {
        Interlocked.Exchange(ref _latestPosData, posData);
    }

    CaptureFrameHeader GenerateHeader(HmdPositionalDataPacket positionalData)
    {
        var time = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new CaptureFrameHeader
        {
            RoutineState = headerFlags,
            LeftEyePitch = positionalData.LeftEyePitch, // Flip this
            LeftEyeYaw = -positionalData.LeftEyeYaw,
            RightEyePitch = positionalData.RightEyePitch, // Flip this
            RightEyeYaw = -positionalData.RightEyeYaw,
            RoutinePitch = positionalData.RoutinePitch,
            RoutineYaw = positionalData.RoutineYaw,
            RoutineDistance = positionalData.RoutineDistance,
            RoutineConvergence = positionalData.RoutineConvergence,
            FovAdjustDistance = positionalData.FovAdjustDistance,
            Timestamp = time,
            TimestampLeft = time,
            TimestampRight = time,
        };
    }

    public Frame? AddFrame(Mat left, Mat right)
    {
        OnCameraFrame();
        var posData = Interlocked.CompareExchange(ref _latestPosData, null, null);
        if (posData == null)
            return null;

        Cv2.ImEncode(".jpg", left, out var leftBuf, EyeCaptureFile.JpegParams);
        Cv2.ImEncode(".jpg", right, out var rightBuf, EyeCaptureFile.JpegParams);

        var header = GenerateHeader(posData);

        var frame = new Frame
        {
            Header = header with
            {
                JpegDataLeftLength = (uint)leftBuf.Length,
                JpegDataRightLength = (uint)rightBuf.Length
            },
            LeftJpeg = leftBuf,
            RightJpeg = rightBuf
        };

        lock (_lock)
        {
            _frames.Add(frame);
        }

        return frame;
    }

    public void WriteBin(string path)
    {
        List<Frame> copy;
        lock (_lock)
        {
            copy = new List<Frame>(_frames);
            _frames.Clear();
        }

        EyeCaptureFile.SaveCapture(path, copy, Volatile.Read(ref _lastCameraFrame));
    }
}
public class BinCollector(uint headerFlags)
{
    private readonly object _lock = new();
    private readonly List<Frame> _frames = new();

    // empty data, because bin
    HmdPositionalDataPacket _positionalData = new HmdPositionalDataPacket();


    private CaptureFrameHeader GenerateHeader()
    {
        var time = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new CaptureFrameHeader
        {
            RoutineState = headerFlags,
            LeftEyePitch = _positionalData.LeftEyePitch,
            LeftEyeYaw = -_positionalData.LeftEyeYaw,
            RightEyePitch = _positionalData.RightEyePitch,
            RightEyeYaw = -_positionalData.RightEyeYaw,
            RoutinePitch = _positionalData.RoutinePitch,
            RoutineYaw = _positionalData.RoutineYaw,
            RoutineDistance = _positionalData.RoutineDistance,
            RoutineConvergence = _positionalData.RoutineConvergence,
            FovAdjustDistance = _positionalData.FovAdjustDistance,
            Timestamp = time,
            TimestampLeft = time,
            TimestampRight = time,
        };
    }

    public Frame AddFrame(Mat left, Mat right)
    {
        Cv2.ImEncode(".jpg", left, out var leftBuf, EyeCaptureFile.JpegParams);
        Cv2.ImEncode(".jpg", right, out var rightBuf, EyeCaptureFile.JpegParams);

        var header = GenerateHeader();

        var frame = new Frame
        {
            Header = header with
            {
                JpegDataLeftLength = (uint)leftBuf.Length,
                JpegDataRightLength = (uint)rightBuf.Length
            },
            LeftJpeg = leftBuf,
            RightJpeg = rightBuf
        };

        lock (_lock)
        {
            _frames.Add(frame);
        }

        return frame;
    }

    public void WriteBin(string path)
    {
        List<Frame> copy;
        lock (_lock)
        {
            copy = new List<Frame>(_frames);
            _frames.Clear();
        }

        EyeCaptureFile.SaveCapture(path, copy, copy.Count == 0 ? 0 : copy[^1].Header.Timestamp);
    }
}
