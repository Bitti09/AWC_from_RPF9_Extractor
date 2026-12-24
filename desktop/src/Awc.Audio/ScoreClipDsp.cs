using Awc.Core.Score;

namespace Awc.Audio;

/// <summary>
/// Stereo biquad filter (RBJ Audio EQ Cookbook) used to apply <c>Type 114</c> (<c>0x72</c>)
/// per-clip filters: mode <c>0</c> = low-pass, mode <c>1</c> = high-pass.
/// </summary>
public sealed class StereoBiquadFilter
{
    private readonly float _b0, _b1, _b2, _a1, _a2;
    private float _x1L, _x2L, _y1L, _y2L;
    private float _x1R, _x2R, _y1R, _y2R;

    public byte Mode { get; }
    public float CutoffHz { get; }
    public float ResonanceQ { get; }

    public StereoBiquadFilter(byte mode, float cutoffHz, float resonanceQ, int sampleRate)
    {
        Mode = mode;
        CutoffHz = Math.Clamp(cutoffHz, 20f, sampleRate * 0.45f);
        ResonanceQ = Math.Max(0.1f, resonanceQ);

        float w0 = 2f * MathF.PI * CutoffHz / sampleRate;
        float cosW = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * ResonanceQ);
        float a0 = 1f + alpha;

        if (mode == 1) // High-pass
        {
            _b0 = (1f + cosW) * 0.5f / a0;
            _b1 = -(1f + cosW) / a0;
            _b2 = (1f + cosW) * 0.5f / a0;
        }
        else // Low-pass
        {
            _b0 = (1f - cosW) * 0.5f / a0;
            _b1 = (1f - cosW) / a0;
            _b2 = (1f - cosW) * 0.5f / a0;
        }

        _a1 = (-2f * cosW) / a0;
        _a2 = (1f - alpha) / a0;
    }

    public void Process(ref float left, ref float right)
    {
        float yL = _b0 * left + _b1 * _x1L + _b2 * _x2L - _a1 * _y1L - _a2 * _y2L;
        _x2L = _x1L;
        _x1L = left;
        _y2L = _y1L;
        _y1L = yL;
        left = yL;

        float yR = _b0 * right + _b1 * _x1R + _b2 * _x2R - _a1 * _y1R - _a2 * _y2R;
        _x2R = _x1R;
        _x1R = right;
        _y2R = _y1R;
        _y1R = yR;
        right = yR;
    }
}

/// <summary>
/// Per-clip DSP helper applying verified GTA VI score automation:
/// <c>Type 112/17</c> dB gain envelopes (summed in dB) and <c>Type 114</c> biquad filters.
/// </summary>
public static class ScoreClipDsp
{
    /// <summary>
    /// Evaluates all volume-dB curves in <paramref name="curves"/> at <paramref name="elapsedSeconds"/>,
    /// sums them in dB, and returns the linear multiplier.
    /// </summary>
    public static float EvaluateGainLinear(IReadOnlyList<ScoreGainCurve> curves, double elapsedSeconds)
    {
        float totalDb = 0f;
        bool any = false;
        for (int i = 0; i < curves.Count; i++)
        {
            var c = curves[i];
            if (!c.IsVolumeDb) continue;
            totalDb += c.EvaluateDb(elapsedSeconds);
            any = true;
        }
        return any ? MathF.Pow(10f, totalDb / 20f) : 1.0f;
    }

    /// <summary>
    /// Creates stereo biquad filters for all supported <c>Type 114</c> modes (0 = low-pass, 1 = high-pass).
    /// Returns null when no supported filter is present.
    /// </summary>
    public static List<StereoBiquadFilter>? CreateFilters(IReadOnlyList<ScoreFilterMod>? mods, int sampleRate)
    {
        if (mods is null || mods.Count == 0)
            return null;

        List<StereoBiquadFilter>? list = null;
        for (int i = 0; i < mods.Count; i++)
        {
            var m = mods[i];
            if (m.Mode is not (0 or 1)) continue;
            list ??= new List<StereoBiquadFilter>(mods.Count);
            list.Add(new StereoBiquadFilter(m.Mode, m.CutoffHz, m.ResonanceQ, sampleRate));
        }
        return list;
    }
}
