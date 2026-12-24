using System;
using System.Diagnostics;

namespace Baballonia.Services.Inference.Filters;

public class OneEuroFilter : IFilter
{
    private readonly float _minCutoff;
    private readonly float _beta;
    private readonly float[] _previousDerivative;
    private readonly float[] _previous;
    private long _lastTimestamp;

    public OneEuroFilter(float[] x0, float minCutoff = 1.0f, float beta = 0.0f)
    {
        _minCutoff = minCutoff;
        _beta = beta;
        _previous = (float[])x0.Clone();
        _previousDerivative = new float[x0.Length];
        _lastTimestamp = Stopwatch.GetTimestamp();
    }

    public float[] Filter(float[] x) => FilterCore(x, owned: false);

    // The default runner hands off a fresh array each frame. Reuse it for the
    // published result and keep the history private to the filter.
    internal float[] FilterOwned(float[] x) => FilterCore(x, owned: true);

    private float[] FilterCore(float[] x, bool owned)
    {
        if (x.Length != _previous.Length)
            throw new ArgumentException($"Input shape does not match initial shape. Expected: {_previous.Length}, got: {x.Length}");

        var now = Stopwatch.GetTimestamp();
        var elapsed = (float)((now - _lastTimestamp) / (double)Stopwatch.Frequency);
        _lastTimestamp = now;
        if (elapsed == 0)
        {
            x.CopyTo(_previous, 0);
            return x;
        }

        // The derivative cutoff is 1 Hz for every channel.
        float derivativeAlpha = SmoothingFactor(elapsed, 1f);
        var output = owned ? x : new float[x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            float previous = _previous[i];
            float derivative = (x[i] - previous) / elapsed;
            float smoothed = derivativeAlpha * derivative + (1 - derivativeAlpha) * _previousDerivative[i];
            _previousDerivative[i] = smoothed;

            float cutoff = _minCutoff + _beta * MathF.Abs(smoothed);
            float alpha = SmoothingFactor(elapsed, cutoff);
            _previous[i] = output[i] = alpha * x[i] + (1 - alpha) * previous;
        }

        return output;
    }

    private static float SmoothingFactor(float elapsed, float cutoff)
    {
        float r = MathF.Tau * cutoff * elapsed;
        return r / (r + 1);
    }
}
