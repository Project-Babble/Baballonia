using Baballonia.Services.Inference.Models;
using OpenCvSharp;
using System;

namespace Baballonia.Services.Inference;

public class DualImageTransformer : IImageTransformer, IDisposable
{
    public ImageTransformer LeftTransformer = new();
    public ImageTransformer RightTransformer = new();

    private readonly Mat[] _eyes = [new Mat(), new Mat()];
    private Mat? _preview;
    private CameraSettings? _lastLeftSettings;
    private CameraSettings? _lastRightSettings;
    private Size _lastLeftTarget;
    private Size _lastRightTarget;
    private long _lastLeftKey;
    private long _lastRightKey;

    // Borrowed until the next Apply. The model can read both planes without re-splitting the preview.
    internal Mat LeftPlane => _eyes[0];
    internal Mat RightPlane => _eyes[1];

    public Mat? Apply(Mat image) => ApplyPlanes(image) ? MergePlanes() : null;

    internal Mat MergePlanes() => ImageCollector.Merge(_eyes);

    // Reuses a single CV_8UC2 buffer for recording/calibration preview subscribers.
    internal Mat MergePlanesIntoPreview()
    {
        _preview ??= new Mat();
        Cv2.Merge(_eyes, _preview);
        return _preview;
    }

    internal void ResetCache()
    {
        _lastLeftSettings = null;
        _lastRightSettings = null;
        _lastLeftKey = 0;
        _lastRightKey = 0;
    }

    internal bool ApplyPlanes(Mat image)
    {
        var halfWidth = image.Width / 2;
        var height = image.Height;
        if (halfWidth == 0 || height == 0)
            return false;

        ResetCache();
        return LeftTransformer.ApplyInto(image, _eyes[0], new Rect(0, 0, halfWidth, height)) &&
               RightTransformer.ApplyInto(image, _eyes[1], new Rect(halfWidth, 0, halfWidth, height));
    }

    internal bool ApplyPair(Mat left, Mat right, long leftKey, long rightKey, out bool leftUpdated, out bool rightUpdated)
    {
        leftUpdated = false;
        rightUpdated = false;

        var leftSettings = LeftTransformer.Transformation;
        var leftTarget = LeftTransformer.TargetSize;
        if (_eyes[0].Empty() || _lastLeftKey != leftKey ||
            !ReferenceEquals(_lastLeftSettings, leftSettings) || _lastLeftTarget != leftTarget)
        {
            if (!LeftTransformer.ApplyInto(left, _eyes[0]))
                return false;
            _lastLeftSettings = leftSettings;
            _lastLeftTarget = leftTarget;
            _lastLeftKey = leftKey;
            leftUpdated = true;
        }

        var rightSettings = RightTransformer.Transformation;
        var rightTarget = RightTransformer.TargetSize;
        if (_eyes[1].Empty() || _lastRightKey != rightKey ||
            !ReferenceEquals(_lastRightSettings, rightSettings) || _lastRightTarget != rightTarget)
        {
            if (!RightTransformer.ApplyInto(right, _eyes[1]))
                return false;
            _lastRightSettings = rightSettings;
            _lastRightTarget = rightTarget;
            _lastRightKey = rightKey;
            rightUpdated = true;
        }

        return true;
    }

    public void Dispose()
    {
        LeftTransformer.Dispose();
        RightTransformer.Dispose();
        _preview?.Dispose();
        _preview = null;
        foreach (var eye in _eyes)
            eye.Dispose();
    }
}
