using System.Buffers.Binary;
using Awc.Audio;
using Awc.Plugin.Rage.Score;
using Xunit;
using Awc.Plugin.Rage.Audio;

namespace Awc.Tests;

public sealed class ScoreCurveTests
{
    [Fact]
    public void ScoreCurve_QuadraticBezier_MatchesDeCasteljau()
    {
        var curve = new ScoreCurve
        {
            StartSeconds = 0f,
            EndSeconds = 4f,
            Points = [(0f, -1f), (4f, 1f)],
            MidPoints = [(2f, 1f)],
        };

        // At endpoints
        Assert.Equal(-1f, curve.Evaluate(0f), 4);
        Assert.Equal(1f, curve.Evaluate(4f), 4);
        // Clamping outside range
        Assert.Equal(-1f, curve.Evaluate(-2f), 4);
        Assert.Equal(1f, curve.Evaluate(10f), 4);
        // At t = 2 (u = 0.5, ta = 1, tb = 3, w = 0.5, va = 0, vb = 1 -> 0.5)
        Assert.Equal(0.5f, curve.Evaluate(2f), 4);
    }

    [Fact]
    public void ScoreCurve_Parse_ReadsPointsAndMidPoints()
    {
        var raw = new byte[20 + 2 * 8 + 4 + 1 * 8];
        raw[0] = 17;
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(8), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(12), 2f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16), 2);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(20), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(24), -1f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(28), 2f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(32), 1f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(36), 1);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(40), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(44), 0.5f);

        var parsed = ScoreCurve.Parse(raw);
        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Points.Length);
        Assert.Single(parsed.MidPoints);
        Assert.Equal(0.25f, parsed.Evaluate(1f), 4);
    }

    [Fact]
    public void ScoreGainCurve_NormalizedToDb_MatchesEngineFormula()
    {
        Assert.Equal(0f, ScoreGainCurve.NormalizedToDb(1.0f), 2);
        Assert.InRange(ScoreGainCurve.NormalizedToDb(0.69f), -9.2f, -8.8f);
        Assert.InRange(ScoreGainCurve.NormalizedToDb(0.0f), -29.2f, -28.8f);
        Assert.Equal(-100f, ScoreGainCurve.NormalizedToDb(-1.0f), 2);
    }

    [Fact]
    public void ScoreFilterMod_Parse_ConvertsMidiAndResonance()
    {
        var raw = new byte[16];
        raw[0] = 114;
        raw[5] = 0; // LowPass
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(8), 69f); // A4 = 440 Hz
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(12), 0f); // Q = 0.71

        var mod = ScoreFilterMod.Parse(raw);
        Assert.NotNull(mod);
        Assert.Equal(0, mod!.Mode);
        Assert.Equal(440f, mod.CutoffHz, 2);
        Assert.Equal(0.71f, mod.ResonanceQ, 3);
    }

    [Fact]
    public void ScoreClipDsp_EvaluateGainLinear_SumsMultipleCurvesInDb()
    {
        var c1 = new ScoreGainCurve
        {
            Mode = 1,
            ParamKind = 2,
            Curve = new ScoreCurve { StartSeconds = 0f, EndSeconds = 1f, Points = [(0f, 0.69f), (1f, 0.69f)] },
        };
        var c2 = new ScoreGainCurve
        {
            Mode = 1,
            ParamKind = 2,
            Curve = new ScoreCurve { StartSeconds = 0f, EndSeconds = 1f, Points = [(0f, 0.69f), (1f, 0.69f)] },
        };
        // Two ~-9 dB curves summed in dB -> ~-18 dB (~0.125 linear)
        float expected = MathF.Pow(10f, (ScoreGainCurve.NormalizedToDb(0.69f) * 2f) / 20f);
        Assert.Equal(expected, ScoreClipDsp.EvaluateGainLinear([c1, c2], 0.5), 4);
    }

    [Fact]
    public void StereoBiquadFilter_LowPassAttenuatesHighFrequency()
    {
        const int rate = 48000;
        var lpf = new StereoBiquadFilter(0, 500f, 0.71f, rate);
        float peakOut = 0f;
        for (int i = 0; i < 4000; i++)
        {
            float s = MathF.Sin(2f * MathF.PI * 10000f * i / rate);
            float l = s, r = s;
            lpf.Process(ref l, ref r);
            if (i > 1000) peakOut = MathF.Max(peakOut, MathF.Abs(l));
        }
        Assert.True(peakOut < 0.05f, $"Expected strong attenuation of 10 kHz sine, got peak {peakOut}");
    }

    [Fact]
    public void ScoreGainCurve_NormalizedToCutoffHz_MatchesExpectedRange()
    {
        Assert.Equal(20000f, ScoreGainCurve.NormalizedToCutoffHz(1.0f), 1);
        Assert.Equal(0f, ScoreGainCurve.NormalizedToCutoffHz(-1.0f), 4);
        float mid = ScoreGainCurve.NormalizedToCutoffHz(0.0f);
        Assert.InRange(mid, 60f, 70f);
    }

    [Fact]
    public void ScoreClipDsp_EvaluateCutoffHz_UsesMinForLpfAndMaxForHpf()
    {
        var lpLow = new ScoreGainCurve
        {
            Mode = 5,
            ParamKind = 2,
            Curve = new ScoreCurve { StartSeconds = 0f, EndSeconds = 1f, Points = [(0f, 0.2f), (1f, 0.2f)] },
        };
        var lpHigh = new ScoreGainCurve
        {
            Mode = 5,
            ParamKind = 2,
            Curve = new ScoreCurve { StartSeconds = 0f, EndSeconds = 1f, Points = [(0f, 0.8f), (1f, 0.8f)] },
        };
        var hpLow = new ScoreGainCurve
        {
            Mode = 7,
            ParamKind = 2,
            Curve = new ScoreCurve { StartSeconds = 0f, EndSeconds = 1f, Points = [(0f, 0.1f), (1f, 0.1f)] },
        };
        var hpHigh = new ScoreGainCurve
        {
            Mode = 7,
            ParamKind = 2,
            Curve = new ScoreCurve { StartSeconds = 0f, EndSeconds = 1f, Points = [(0f, 0.6f), (1f, 0.6f)] },
        };

        Assert.True(ScoreClipDsp.EvaluateCutoffHz([lpLow, lpHigh, hpLow, hpHigh], 0.5, out var lpf, out var hpf));
        Assert.Equal(ScoreGainCurve.NormalizedToCutoffHz(0.2f), lpf!.Value, 2);
        Assert.Equal(ScoreGainCurve.NormalizedToCutoffHz(0.6f), hpf!.Value, 2);
    }
}
