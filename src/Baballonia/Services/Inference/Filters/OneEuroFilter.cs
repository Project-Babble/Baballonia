using System;
using System.Diagnostics;

namespace Baballonia.Services.Inference.Filters;

public class OneEuroFilter : IFilter
{
    private static readonly double InvStopwatchFrequency = 1.0 / Stopwatch.Frequency;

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
        var previous = _previous;
        if (x.Length != previous.Length)
            throw new ArgumentException($"Input shape does not match initial shape. Expected: {previous.Length}, got: {x.Length}");

        var now = Stopwatch.GetTimestamp();
        var elapsed = (float)((now - _lastTimestamp) * InvStopwatchFrequency);
        _lastTimestamp = now;
        if (elapsed <= 0f)
        {
            x.CopyTo(previous, 0);
            return owned ? x : (float[])x.Clone();
        }

        float tauElapsed = MathF.Tau * elapsed;
        var output = owned ? x : new float[x.Length];

        if (_beta == 0f)
        {
            float r = tauElapsed * _minCutoff;
            float alpha = r / (r + 1f);
            for (int i = 0; i < x.Length; i++)
            {
                float prev = previous[i];
                previous[i] = output[i] = prev + alpha * (x[i] - prev);
            }
            return output;
        }

        // The derivative cutoff is 1 Hz for every channel.
        float invElapsed = 1f / elapsed;
        float derivativeAlpha = tauElapsed / (tauElapsed + 1f);
        float minCutoff = _minCutoff;
        float beta = _beta;
        var previousDerivative = _previousDerivative;

        for (int i = 0; i < x.Length; i++)
        {
            float prev = previous[i];
            float val = x[i];
            float derivative = (val - prev) * invElapsed;
            float prevDeriv = previousDerivative[i];
            float smoothed = prevDeriv + derivativeAlpha * (derivative - prevDeriv);
            previousDerivative[i] = smoothed;

            float r = tauElapsed * (minCutoff + beta * MathF.Abs(smoothed));
            float alpha = r / (r + 1f);
            previous[i] = output[i] = prev + alpha * (val - prev);
        }

        return output;
    }
}
