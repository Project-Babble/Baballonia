using OpenCvSharp;
using System;

namespace Baballonia.Services.Inference;

public sealed class ImageCollector : IImageTransformer, IDisposable
{
    private const int HistoryLength = 4;
    private readonly Mat[] _planes = new Mat[HistoryLength * 2];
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
        var right = _planes[^2];
        var left = _planes[^1];
        Cv2.ExtractChannel(image, right, 1);
        Cv2.ExtractChannel(image, left, 0);
        return CollectPlanes(left, right);
    }

    internal Mat[]? CollectPlanes(Mat leftSource, Mat rightSource)
    {
        if (_frames != 0 && leftSource.Size() != _planes[0].Size())
            Reset();

        var right = _planes[^2];
        var left = _planes[^1];
        Cv2.EqualizeHist(rightSource, right);
        Cv2.EqualizeHist(leftSource, left);
        Array.Copy(_planes, 0, _planes, 2, _planes.Length - 2);
        _planes[0] = right;
        _planes[1] = left;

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
        foreach (var plane in _planes)
            plane.Dispose();
    }
}
