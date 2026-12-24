using System;
using System.Diagnostics;

namespace Baballonia.Services.Inference.Filters;

public class OneEuroFilter : IFilter
{
    private readonly float _minCutoff;
    private readonly float _beta;
    private readonly float[] _previousDerivative;
    private float[] _previous;
    private long _lastTimestamp;

    public OneEuroFilter(float[] x0, float minCutoff = 1.0f, float beta = 0.0f)
    {
        _minCutoff = minCutoff;
        _beta = beta;
        _previous = (float[])x0.Clone();
        _previousDerivative = new float[x0.Length];
        _lastTimestamp = Stopwatch.GetTimestamp();
    }

    public float[] Filter(float[] x)
    {
        if (x.Length != _previous.Length)
            throw new ArgumentException($"Input shape does not match initial shape. Expected: {_previous.Length}, got: {x.Length}");

        var now = Stopwatch.GetTimestamp();
        var elapsed = (float)((now - _lastTimestamp) / (double)Stopwatch.Frequency);
        _lastTimestamp = now;
        if (elapsed == 0)
        {
            _previous = (float[])x.Clone();
            return x;
        }

        // The derivative cutoff is 1 Hz for every channel. Only the output array
        // escapes this call, and consumers may still be using the previous one.
        float derivativeAlpha = SmoothingFactor(elapsed, 1f);
        var output = new float[x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            float previous = _previous[i];
            float derivative = (x[i] - previous) / elapsed;
            float smoothed = derivativeAlpha * derivative + (1 - derivativeAlpha) * _previousDerivative[i];
            _previousDerivative[i] = smoothed;

            float cutoff = _minCutoff + _beta * MathF.Abs(smoothed);
            float alpha = SmoothingFactor(elapsed, cutoff);
            output[i] = alpha * x[i] + (1 - alpha) * previous;
        }

        _previous = output;
        return output;
    }

    private static float SmoothingFactor(float elapsed, float cutoff)
    {
        float r = MathF.Tau * cutoff * elapsed;
        return r / (r + 1);
    }
}
