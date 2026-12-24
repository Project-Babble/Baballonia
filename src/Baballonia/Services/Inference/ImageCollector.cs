using OpenCvSharp;
using System;

namespace Baballonia.Services.Inference;

public sealed class ImageCollector : IImageTransformer, IDisposable
{
    private const int HistoryLength = 4;
    private readonly Mat[] _planes = new Mat[HistoryLength * 2];
    private (Mat Source, InputArray Input)? _leftInput;
    private (Mat Source, InputArray Input)? _rightInput;
    private Size _frameSize;
    private int _frames;

    public ImageCollector()
    {
        for (int i = 0; i < _planes.Length; i++)
            _planes[i] = new Mat();
    }

    public Mat? Apply(Mat image)
    {
        var planes = CollectPlanes(image);
        return planes == null ? null : Merge(planes);
    }

    // The stable model consumes four pairs, newest first, right before left.
    // These planes stay owned by the collector and are reused on the next call.
    internal Mat[]? CollectPlanes(Mat image)
    {
        using var input = InputArray.Create(image);
        Cv2.ExtractChannel(input, _planes[^2], 1);
        Cv2.ExtractChannel(input, _planes[^1], 0);
        using var right = InputArray.Create(_planes[^2]);
        using var left = InputArray.Create(_planes[^1]);
        return CollectPlanes(left, right, image.Size());
    }

    internal Mat[]? CollectPlanes(Mat leftSource, Mat rightSource)
    {
        return CollectPlanes(GetInput(leftSource, ref _leftInput), GetInput(rightSource, ref _rightInput), leftSource.Size());
    }

    // DualImageTransformer refills the same two Mats each frame. OpenCV's array adapters
    // reference the Mat headers, so they can follow resizes without new native wrappers.
    private static InputArray GetInput(Mat source, ref (Mat Source, InputArray Input)? cached)
    {
        source.ThrowIfDisposed();
        if (cached is { } current && ReferenceEquals(current.Source, source))
            return current.Input;

        var input = InputArray.Create(source);
        cached?.Input.Dispose();
        cached = (source, input);
        return input;
    }

    private Mat[]? CollectPlanes(InputArray left, InputArray right, Size size)
    {
        if (_frames != 0 && size != _frameSize)
            Reset();
        _frameSize = size;

        var rightPlane = _planes[^2];
        var leftPlane = _planes[^1];
        Cv2.EqualizeHist(right, rightPlane);
        Cv2.EqualizeHist(left, leftPlane);
        Array.Copy(_planes, 0, _planes, 2, _planes.Length - 2);
        _planes[0] = rightPlane;
        _planes[1] = leftPlane;

        // Preserve the original warm-up: first inference uses frames 5, 4, 3 and 2.
        if (_frames < HistoryLength)
        {
            _frames++;
            return null;
        }

        return _planes;
    }

    internal static Mat Merge(Mat[] planes)
    {
        var merged = new Mat();
        try
        {
            Cv2.Merge(planes, merged);
            return merged;
        }
        catch
        {
            merged.Dispose();
            throw;
        }
    }

    internal void Reset() => _frames = 0;

    public void Dispose()
    {
        _leftInput?.Input.Dispose();
        _rightInput?.Input.Dispose();
        foreach (var plane in _planes)
            plane.Dispose();
    }
}
