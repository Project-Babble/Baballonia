using System;

namespace Baballonia.Helpers;

public static class FloatExtensions
{
    public static float Remap(this float value, float inputMin, float inputMax, float min, float max)
    {
        if (!float.IsFinite(min) || !float.IsFinite(max) || min > max)
            return 0f;
        if (!float.IsFinite(value))
            return Math.Clamp(0f, min, max);

        // A freshly seeded auto-calibration has identical bounds. Preserve the sample
        // until the channel moves enough to establish a usable range.
        var span = inputMax - inputMin;
        if (!float.IsFinite(span) || Math.Abs(span) < 1e-6f)
            return Math.Clamp(value, min, max);

        return min + (value - inputMin) * (max - min) / span;
    }
}
