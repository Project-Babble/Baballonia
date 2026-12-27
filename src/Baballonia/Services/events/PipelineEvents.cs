using OpenCvSharp;
using System;

namespace Baballonia.Services.events;

public class FacePipelineEvents
{
    public readonly record struct NewFrameEvent(Mat image);

    public readonly record struct NewTransformedFrameEvent(Mat image);

    public readonly record struct NewFilteredResultEvent(float[] result);

    public record ExceptionEvent(Exception exception);
}
public class EyePipelineEvents
{
    public readonly record struct NewFrameEvent(Mat image);

    public readonly record struct NewTransformedFrameEvent(Mat image)
    {
        public bool HasStaleEye { get; init; }
    }

    public readonly record struct NewTransformedPlanesEvent(Mat Left, Mat Right);

    public readonly record struct NewFilteredResultEvent(float[] result);

    public record ExceptionEvent(Exception exception);
}
