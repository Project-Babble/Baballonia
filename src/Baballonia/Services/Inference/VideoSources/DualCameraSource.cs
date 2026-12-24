using Baballonia.Services.Inference.Enums;
using OpenCvSharp;
using System;
using System.Linq;
using System.Threading;

namespace Baballonia.Services.Inference;

public class DualCameraSource : IVideoSource
{
    private readonly object _gate = new();
    private IVideoSource? _left;
    private IVideoSource? _right;
    private Mat? _lastLeft;
    private Mat? _lastRight;
    private const int MaxCalibrationSkewMs = 200; // Same age limit as the gaze pose.
    private long _leftTick, _rightTick;
    internal bool HasStaleEye { get; private set; }
    private WaitHandle[] _leftHandles = [];
    private WaitHandle[] _rightHandles = [];
    private WaitHandle[] _handles = [];

    public IVideoSource? LeftCam
    {
        get { lock (_gate) return _left; }
        set { lock (_gate) Replace(ref _left, value, ref _lastLeft); }
    }

    public IVideoSource? RightCam
    {
        get { lock (_gate) return _right; }
        set { lock (_gate) Replace(ref _right, value, ref _lastRight); }
    }

    // The manager may transfer a camera to a different source. Only release our cached image.
    private static void Replace(ref IVideoSource? camera, IVideoSource? replacement, ref Mat? cached)
    {
        if (ReferenceEquals(camera, replacement)) return;
        camera = replacement;
        cached?.Dispose();
        cached = null;
    }

    public bool Start() => (LeftCam?.Start() ?? true) & (RightCam?.Start() ?? true);
    public bool Stop() => (LeftCam?.Stop() ?? true) & (RightCam?.Stop() ?? true);

    public WaitHandle[] GetFrameWaitHandles()
    {
        lock (_gate)
        {
            var left = _left?.GetFrameWaitHandles() ?? Array.Empty<WaitHandle>();
            var right = _right?.GetFrameWaitHandles() ?? Array.Empty<WaitHandle>();
            // A legacy, polling-only source must still run if its signalling peer stalls.
            if ((_left != null && left.Length == 0) || (_right != null && right.Length == 0))
                return [];
            if (!ReferenceEquals(left, _leftHandles) || !ReferenceEquals(right, _rightHandles))
            {
                _leftHandles = left;
                _rightHandles = right;
                _handles = left.Length == 0 ? right : right.Length == 0 ? left : left.Union(right).ToArray();
            }
            return _handles;
        }
    }

    // Never wait for the slower camera. Pair fresh input with the last frame from the other eye.
    public Mat? GetFrame(ColorType? color = null)
    {
        lock (_gate)
        {
            var freshLeft = Refresh(_left, color, ref _lastLeft);
            var freshRight = Refresh(_right, color, ref _lastRight);
            if (!freshLeft && !freshRight) return null;

            var left = _lastLeft;
            var right = _lastRight;
            // Keep live tracking responsive when one reader stalls, but don't
            // train on a repeated or frozen eye as if it were a new pair.
            var now = Environment.TickCount64;
            if (freshLeft) _leftTick = now;
            if (freshRight) _rightTick = now;
            HasStaleEye = _left != null && _right != null &&
                (left == null || right == null || now - Math.Min(_leftTick, _rightTick) > MaxCalibrationSkewMs);
            if (left == null || right == null)
            {
                // Copy the available eye twice in one call. Keep it only if the other
                // camera is attached and may need this frame when it next delivers.
                var single = left ?? right!;
                if (_left != null && _right != null) return Cv2.Repeat(single, 1, 2);
                _lastLeft = _lastRight = null;
                using (single) return Cv2.Repeat(single, 1, 2);
            }

            var type = left.Type();
            if (type != right.Type()) return null;

            var leftSize = left.Size();
            var rightSize = right.Size();
            var width = Math.Min(leftSize.Width, rightSize.Width);
            var height = Math.Min(leftSize.Height, rightSize.Height);
            var result = new Mat(height, width * 2, type);
            try
            {
                // Write straight into the two output halves, without resizing matching frames.
                CopyHalf(left, leftSize, result, new Rect(0, 0, width, height));
                CopyHalf(right, rightSize, result, new Rect(width, 0, width, height));
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
    }

    private static bool Refresh(IVideoSource? camera, ColorType? color, ref Mat? cache)
    {
        // GetFrame transfers ownership. Retain that Mat directly instead of allocating
        // another managed object and native OpenCV header for every incoming frame.
        var image = Acquire(camera, color);
        if (image == null) return false;
        cache?.Dispose();
        cache = image;
        return true;
    }

    private static void CopyHalf(Mat image, Size imageSize, Mat result, Rect bounds)
    {
        using var half = new Mat(result, bounds);
        if (imageSize.Width == bounds.Width && imageSize.Height == bounds.Height)
            image.CopyTo(half);
        else
            Cv2.Resize(image, half, new Size(bounds.Width, bounds.Height));
    }

    private static Mat? Acquire(IVideoSource? camera, ColorType? color)
    {
        if (camera == null) return null;
        try
        {
            var frame = camera.GetFrame(color);
            if (frame == null || !frame.Empty()) return frame;
            frame.Dispose();
            return null;
        }
        catch (InvalidOperationException)
        {
            // A camera that disconnected during this tick should not interrupt its peer.
            return null;
        }
    }

    public void Dispose()
    {
        IVideoSource? left, right;
        lock (_gate)
        {
            left = _left;
            right = _right;
            Replace(ref _left, null, ref _lastLeft);
            Replace(ref _right, null, ref _lastRight);
            _handles = _leftHandles = _rightHandles = [];
        }
        try { left?.Dispose(); }
        finally { if (!ReferenceEquals(left, right)) right?.Dispose(); }
    }
}
