namespace Awc.Audio;

/// <summary>
/// Transition fade curve shapes matching <c>awc_radio.curve_value</c>.
/// </summary>
public static class CrossfadeCurves
{
    /// <summary>
    /// Evaluates a normalized fade curve for <paramref name="x"/> in [0, 1].
    /// </summary>
    public static float Evaluate(int shape, double x)
    {
        double t = Math.Clamp(x, 0.0, 1.0);
        return shape switch
        {
            0 => (float)t,                                           // linear
            1 => (float)Math.Sin(t * Math.PI * 0.5),                 // equal-power sine fade-in
            2 => (float)(1.0 - Math.Cos(t * Math.PI * 0.5)),         // cosine ease-in
            3 => (float)(t * t),                                     // quadratic / exponential
            4 => (float)(0.5 - 0.5 * Math.Cos(t * Math.PI)),         // smoothstep / S-curve
            _ => (float)t,
        };
    }

    public static float EvaluateFadeOut(int shape, double x) =>
        Evaluate(shape, 1.0 - Math.Clamp(x, 0.0, 1.0));
}

/// <summary>
/// A time span in seconds during which speech plays over music and the music must duck.
/// </summary>
public readonly record struct DuckWindow(double StartSeconds, double EndSeconds);

/// <summary>
/// Sample-accurate DJ talk ducking envelope matching <c>awc_dj.py</c> (<c>DUCK = 0.25</c>, <c>RAMP = 0.35 s</c>).
/// Music smoothly steps down under DJ speech, news, adverts, or jingles without ever fading the speech itself.
/// </summary>
public sealed class DuckingGainEnvelope
{
    public const float DefaultDuckGain = 0.25f;
    public const double DefaultRampSeconds = 0.35;

    private readonly List<DuckWindow> _windows;
    public float DuckGain { get; }
    public double RampSeconds { get; }

    public DuckingGainEnvelope(
        IEnumerable<DuckWindow> windows,
        float duckGain = DefaultDuckGain,
        double rampSeconds = DefaultRampSeconds)
    {
        DuckGain = Math.Clamp(duckGain, 0.0f, 1.0f);
        RampSeconds = Math.Max(0.001, rampSeconds);
        _windows = MergeWindows(windows);
    }

    public float EvaluateAt(double seconds)
    {
        if (_windows.Count == 0)
        {
            return 1.0f;
        }

        float minGain = 1.0f;
        foreach (var w in _windows)
        {
            if (seconds < w.StartSeconds - RampSeconds || seconds > w.EndSeconds + RampSeconds)
            {
                continue;
            }

            float g;
            if (seconds >= w.StartSeconds && seconds <= w.EndSeconds)
            {
                g = DuckGain;
            }
            else if (seconds < w.StartSeconds)
            {
                double t = (seconds - (w.StartSeconds - RampSeconds)) / RampSeconds;
                g = 1.0f - (1.0f - DuckGain) * (float)Math.Clamp(t, 0.0, 1.0);
            }
            else
            {
                double t = (seconds - w.EndSeconds) / RampSeconds;
                g = DuckGain + (1.0f - DuckGain) * (float)Math.Clamp(t, 0.0, 1.0);
            }

            if (g < minGain)
            {
                minGain = g;
            }
        }

        return minGain;
    }

    private static List<DuckWindow> MergeWindows(IEnumerable<DuckWindow> windows)
    {
        var sorted = windows.Where(w => w.EndSeconds > w.StartSeconds).OrderBy(w => w.StartSeconds).ToList();
        if (sorted.Count <= 1)
        {
            return sorted;
        }

        var merged = new List<DuckWindow> { sorted[0] };
        for (int i = 1; i < sorted.Count; i++)
        {
            var prev = merged[^1];
            var cur = sorted[i];
            if (cur.StartSeconds <= prev.EndSeconds)
            {
                merged[^1] = new DuckWindow(prev.StartSeconds, Math.Max(prev.EndSeconds, cur.EndSeconds));
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }
}
