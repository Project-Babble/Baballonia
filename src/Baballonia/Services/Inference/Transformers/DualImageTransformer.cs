using OpenCvSharp;
using System;

namespace Baballonia.Services.Inference;

public class DualImageTransformer : IImageTransformer, IDisposable
{
    public ImageTransformer LeftTransformer = new();
    public ImageTransformer RightTransformer = new();

    private readonly Mat[] _eyes = [new Mat(), new Mat()];

    // Borrowed until the next Apply. The model can read both planes without re-splitting the preview.
    internal Mat LeftPlane => _eyes[0];
    internal Mat RightPlane => _eyes[1];

    public Mat? Apply(Mat image) => ApplyPlanes(image) ? MergePlanes() : null;

    internal Mat MergePlanes() => ImageCollector.Merge(_eyes);

    internal bool ApplyPlanes(Mat image)
    {
        var halfWidth = image.Width / 2;
        var height = image.Height;
        if (halfWidth == 0 || height == 0)
            return false;

        return LeftTransformer.ApplyInto(image, _eyes[0], new Rect(0, 0, halfWidth, height)) &&
               RightTransformer.ApplyInto(image, _eyes[1], new Rect(halfWidth, 0, halfWidth, height));
    }

    public void Dispose()
    {
        LeftTransformer.Dispose();
        RightTransformer.Dispose();
        foreach (var eye in _eyes)
            eye.Dispose();
    }
}
