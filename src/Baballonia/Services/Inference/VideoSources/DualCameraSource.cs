using Baballonia.Services.Inference.Enums;
using Baballonia.Services.Inference.VideoSources;
using OpenCvSharp;
using System;
using System.Linq;
using System.Threading;

namespace Baballonia.Services.Inference;

internal delegate bool EyePairConsumer<TState>(ref TState state, Mat left, Mat right, long leftKey, long rightKey);

public class DualCameraSource : IVideoSource
{
    private static long s_instanceSeq;

    private readonly object _gate = new();
    private IVideoSource? _left;
    private IVideoSource? _right;
    private Mat? _lastLeft;
    private Mat? _lastRight;
    private const int MaxCalibrationSkewMs = 200; // Same age limit as the gaze pose.
    private long _leftTick, _rightTick;
    private long _leftSeq, _rightSeq;
    private volatile bool _hasStaleEye;
    private volatile bool _bothCamerasAttached;
    internal bool HasStaleEye { get => _hasStaleEye; private set => _hasStaleEye = value; }
    private WaitHandle[] _leftHandles = [];
    private WaitHandle[] _rightHandles = [];
    private WaitHandle[] _handles = [];

    public DualCameraSource()
    {
        var baseSeq = Interlocked.Increment(ref s_instanceSeq) << 32;
        _leftSeq = baseSeq;
        _rightSeq = baseSeq;
    }

    internal bool HasPendingLeft => Volatile.Read(ref _left) is SingleCameraSource { HasPendingFrame: true };
    internal bool HasPendingRight => Volatile.Read(ref _right) is SingleCameraSource { HasPendingFrame: true };
    internal bool HasPendingFrame => HasPendingLeft || HasPendingRight;

    internal bool HasTwoLiveFeeds
    {
        get
        {
            if (!_bothCamerasAttached || _hasStaleEye)
                return false;

            var left = Volatile.Read(ref _left);
            var right = Volatile.Read(ref _right);
            return left != null && right != null &&
                   (left is not SingleCameraSource leftSingle || leftSingle.GetFrameWaitHandles().Length > 0) &&
                   (right is not SingleCameraSource rightSingle || rightSingle.GetFrameWaitHandles().Length > 0);
        }
    }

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
    private void Replace(ref IVideoSource? camera, IVideoSource? replacement, ref Mat? cached)
    {
        if (ReferenceEquals(camera, replacement)) return;
        var previousCamera = camera;
        var previousCache = cached;
        Volatile.Write(ref camera, replacement);
        cached = null;
        _bothCamerasAttached = _left != null && _right != null;
        if (previousCache != null)
            ReleaseFrame(previousCamera, previousCache);
    }

    public bool Start() => (LeftCam?.Start() ?? true) & (RightCam?.Start() ?? true);
    public bool Stop() => (LeftCam?.Stop() ?? true) & (RightCam?.Stop() ?? true);

    public WaitHandle[] GetFrameWaitHandles()
    {
        lock (_gate)
        {
            var left = _left?.GetFrameWaitHandles() ?? Array.Empty<WaitHandle>();
            var right = _right?.GetFrameWaitHandles() ?? Array.Empty<WaitHandle>();
            // A legacy, polling-only source must still run if its signalling peer stalls,
            // but a disposed SingleCameraSource should simply be omitted so the live peer stays event-driven.
            var leftLegacyPolling = _left != null && left.Length == 0 && _left is not SingleCameraSource;
            var rightLegacyPolling = _right != null && right.Length == 0 && _right is not SingleCameraSource;
            if (leftLegacyPolling || rightLegacyPolling)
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

    // Zero-stitch eye acquisition: passes the borrowed left/right Mats and monotonic per-eye keys
    // directly to the consumer while holding _gate only for corruption checking and plane transformation.
    internal bool WithEyePair(ColorType? color, Func<Mat, Mat, long, long, bool> consume)
    {
        return WithEyePair(
            color,
            ref consume,
            static (ref Func<Mat, Mat, long, long, bool> cb, Mat left, Mat right, long leftKey, long rightKey) =>
                cb(left, right, leftKey, rightKey));
    }

    internal bool WithEyePair<TState>(ColorType? color, TState state, Func<TState, Mat, Mat, long, long, bool> consume)
    {
        var pair = (state, consume);
        return WithEyePair(
            color,
            ref pair,
            static (ref (TState state, Func<TState, Mat, Mat, long, long, bool> consume) p, Mat left, Mat right, long leftKey, long rightKey) =>
                p.consume(p.state, left, right, leftKey, rightKey));
    }

    internal bool WithEyePair<TState>(ColorType? color, ref TState state, EyePairConsumer<TState> consume)
    {
        lock (_gate)
        {
            var freshLeft = Refresh(_left, color, ref _lastLeft);
            var freshRight = Refresh(_right, color, ref _lastRight);
            if (!freshLeft && !freshRight) return false;

            var now = Environment.TickCount64;
            if (freshLeft)
            {
                _leftTick = now;
                _leftSeq++;
            }
            if (freshRight)
            {
                _rightTick = now;
                _rightSeq++;
            }

            var left = _lastLeft;
            var right = _lastRight;
            HasStaleEye = _left != null && _right != null &&
                (left == null || right == null || now - Math.Min(_leftTick, _rightTick) > MaxCalibrationSkewMs);

            if (left == null || right == null)
            {
                var single = left ?? right!;
                var leftKey = left != null ? _leftSeq : -_rightSeq;
                var rightKey = right != null ? _rightSeq : -_leftSeq;
                if (_left != null && _right != null)
                    return consume(ref state, single, single, leftKey, rightKey);

                var owner = left != null ? _left : _right;
                _lastLeft = _lastRight = null;
                try
                {
                    return consume(ref state, single, single, leftKey, rightKey);
                }
                finally
                {
                    ReleaseFrame(owner, single);
                }
            }

            if (left.Type() != right.Type())
                return false;

            return consume(ref state, left, right, _leftSeq, _rightSeq);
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
            if (freshLeft)
            {
                _leftTick = now;
                _leftSeq++;
            }
            if (freshRight)
            {
                _rightTick = now;
                _rightSeq++;
            }
            HasStaleEye = _left != null && _right != null &&
                (left == null || right == null || now - Math.Min(_leftTick, _rightTick) > MaxCalibrationSkewMs);
            if (left == null || right == null)
            {
                // Copy the available eye twice in one call. Keep it only if the other
                // camera is attached and may need this frame when it next delivers.
                var single = left ?? right!;
                if (_left != null && _right != null) return Cv2.Repeat(single, 1, 2);
                var owner = left != null ? _left : _right;
                _lastLeft = _lastRight = null;
                try
                {
                    return Cv2.Repeat(single, 1, 2);
                }
                finally
                {
                    ReleaseFrame(owner, single);
                }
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
        var previous = cache;
        cache = image;
        if (previous != null)
            ReleaseFrame(camera, previous);
        return true;
    }

    private static void ReleaseFrame(IVideoSource? camera, Mat frame)
    {
        if (camera is SingleCameraSource scs)
            scs.ReleaseFrame(frame);
        else
            frame.Dispose();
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
