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
            using var newLeft = Acquire(_left, color);
            using var newRight = Acquire(_right, color);
            if (newLeft == null && newRight == null) return null;

            // Keep a shared OpenCV header only when a second camera can need this image later.
            UpdateCache(newLeft, ref _lastLeft, _right != null);
            UpdateCache(newRight, ref _lastRight, _left != null);

            var left = newLeft ?? _lastLeft ?? newRight!;
            var right = newRight ?? _lastRight ?? left;
            if (left.Type() != right.Type()) return null;

            var width = Math.Min(left.Cols, right.Cols);
            var height = Math.Min(left.Rows, right.Rows);
            var result = new Mat(height, width * 2, left.Type());
            try
            {
                // Write straight into the two output halves, without resizing matching frames.
                CopyHalf(left, result, new Rect(0, 0, width, height));
                CopyHalf(right, result, new Rect(width, 0, width, height));
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
    }

    private static void UpdateCache(Mat? image, ref Mat? cache, bool hasPeer)
    {
        if (image == null) return;
        cache?.Dispose();
        cache = hasPeer ? new Mat(image, new Rect(0, 0, image.Width, image.Height)) : null;
    }

    private static void CopyHalf(Mat image, Mat result, Rect bounds)
    {
        using var half = new Mat(result, bounds);
        if (image.Width == bounds.Width && image.Height == bounds.Height)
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
