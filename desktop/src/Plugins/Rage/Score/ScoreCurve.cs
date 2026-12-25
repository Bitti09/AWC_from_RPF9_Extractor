using System.Buffers.Binary;

namespace Awc.Plugin.Rage.Score;

/// <summary>
/// A parsed <c>Type 17</c> (<c>0x11</c>) curve object from the audio curves MetaFile (chunk 256).
/// Stores control points and optional quadratic Bezier midpoints.
/// </summary>
public sealed class ScoreCurve
{
    public float StartSeconds { get; init; }
    public float EndSeconds { get; init; }
    public (float T, float V)[] Points { get; init; } = [];
    public (float T, float V)[] MidPoints { get; init; } = [];

    /// <summary>Parses a raw <c>Type 17</c> (<c>0x11</c>) curve payload, or returns null if invalid.</summary>
    public static ScoreCurve? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20 || data[0] != 17)
            return null;

        float t0 = ReadF32(data, 8);
        float t1 = ReadF32(data, 12);
        uint nPts = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
        if (nPts == 0 || nPts > 4096 || 20L + nPts * 8L > data.Length)
            return null;

        var pts = new (float T, float V)[nPts];
        int pos = 20;
        for (int i = 0; i < nPts; i++, pos += 8)
            pts[i] = (ReadF32(data, pos), ReadF32(data, pos + 4));

        (float T, float V)[] mids = [];
        if (pos + 4 <= data.Length)
        {
            uint nMid = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (nMid <= 4096 && pos + nMid * 8L <= data.Length)
            {
                mids = new (float T, float V)[nMid];
                for (int i = 0; i < nMid; i++, pos += 8)
                    mids[i] = (ReadF32(data, pos), ReadF32(data, pos + 4));
            }
        }

        return new ScoreCurve
        {
            StartSeconds = t0,
            EndSeconds = t1,
            Points = pts,
            MidPoints = mids,
        };
    }

    /// <summary>
    /// Evaluates the curve at <paramref name="timeSec"/> using quadratic Bezier
    /// (de Casteljau) interpolation when segment midpoints are present.
    /// </summary>
    public float Evaluate(float timeSec)
    {
        int n = Points.Length;
        if (n == 0) return 0f;
        if (timeSec <= Points[0].T) return Points[0].V;
        if (timeSec >= Points[n - 1].T) return Points[n - 1].V;
        if (n == 1) return Points[0].V;

        int seg = 0;
        for (int i = 0; i + 1 < n; i++)
        {
            seg = i;
            if (Points[i + 1].T > timeSec)
                break;
        }

        var (t0, v0) = Points[seg];
        var (t1, v1) = Points[seg + 1];
        if (t1 == t0) return v0;

        float dt = MathF.Max(1e-6f, t1 - t0);
        float u = (timeSec - t0) / dt;

        // When no mid/tangent point is present, fall back to linear interpolation.
        if (seg >= MidPoints.Length)
            return v0 + (v1 - v0) * u;

        var (tm, vm) = MidPoints[seg];
        float ta = t0 + (tm - t0) * u;
        float tb = tm + (t1 - tm) * u;
        float w = Math.Clamp((timeSec - ta) / MathF.Max(1e-6f, tb - ta), 0f, 1f);
        float va = v0 + (vm - v0) * u;
        float vb = vm + (v1 - vm) * u;
        return va + (vb - va) * w;
    }

    private static float ReadF32(ReadOnlySpan<byte> d, int offset) =>
        BitConverter.Int32BitsToSingle((int)BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(offset, 4)));
}

/// <summary>
/// A parsed <c>Type 112</c> (<c>0x70</c>) clip curve binding paired with its resolved <see cref="ScoreCurve"/>.
/// </summary>
public sealed class ScoreGainCurve
{
    public byte Flags { get; init; }
    public byte Mode { get; init; }       // T112 +0x05 (1 = volume dB, 2..4 = blend/pan, 5 = LPF cutoff, 6 = no-op, 7 = HPF cutoff, 9 = BPM)
    public byte ParamKind { get; init; }  // T112 +0x06 (2 = normalized [-1..+1], 3 = BPM)
    public float OffsetSeconds { get; init; }     // T112 +0x0C
    public float LoopStartSeconds { get; init; }  // T112 +0x10
    public ScoreCurve Curve { get; init; } = new();

    public bool IsVolumeDb => Mode == 1 && ParamKind == 2;
    public bool IsLpfCutoff => Mode == 5 && ParamKind == 2;
    public bool IsHpfCutoff => Mode == 7 && ParamKind == 2;
    public bool Loops => (Flags & 3) != 0;

    /// <summary>
    /// Evaluates the raw curve value at <paramref name="elapsedSeconds"/> applying the
    /// configured offset and loop wrapping.
    /// </summary>
    public float EvaluateRaw(double elapsedSeconds)
    {
        double t = elapsedSeconds + OffsetSeconds;
        double span = Curve.EndSeconds - Curve.StartSeconds;
        if (Loops && span > 1e-6)
        {
            double loopStart = LoopStartSeconds > 0f ? LoopStartSeconds : 0.0;
            double loopLen = span - loopStart;
            if (loopLen > 1e-6)
            {
                if (loopStart > 0.0 && t > loopStart)
                    t = ((t - loopStart) % loopLen) + loopStart;
                else if (loopStart <= 0.0)
                    t %= loopLen;
                if (t < 0.0) t += loopLen;
            }
        }
        else if (t > Curve.EndSeconds)
        {
            t = Curve.EndSeconds;
        }

        return Curve.Evaluate((float)t);
    }

    /// <summary>
    /// Converts a normalized curve value (<c>[-1..+1]</c>) to gain in dB for
    /// volume-dB curve bindings (<c>Mode == 1, ParamKind == 2</c>).
    /// </summary>
    public static float NormalizedToDb(float value)
    {
        float x = Math.Clamp(0.5f * value + 0.5f, 0f, 1f);
        float y = (70f * x + 29f >= 0f) ? MathF.Exp(11.6267f * x - 11.6267f) : 0f;
        float lin = MathF.Pow(y, 0.575f) * MathF.Min(1f, 11.6667f * x);
        return lin >= 1e-5f ? 20f * MathF.Log10(lin) : -100f;
    }

    /// <summary>Evaluates the volume attenuation in dB at <paramref name="elapsedSeconds"/>.</summary>
    public float EvaluateDb(double elapsedSeconds) => NormalizedToDb(EvaluateRaw(elapsedSeconds));

    /// <summary>
    /// Converts a normalized curve value (<c>[-1..+1]</c>) to filter cutoff frequency in Hz
    /// for cutoff curve bindings (<c>Mode == 5</c> LPF, <c>Mode == 7</c> HPF).
    /// </summary>
    public static float NormalizedToCutoffHz(float value)
    {
        float x = Math.Clamp(0.5f * value + 0.5f, 0f, 1f);
        if (x <= 0f) return 0f;
        return 20000f * MathF.Exp(11.513367f * x - 11.513367f);
    }

    /// <summary>Evaluates the filter cutoff frequency in Hz at <paramref name="elapsedSeconds"/>.</summary>
    public float EvaluateCutoffHz(double elapsedSeconds) => NormalizedToCutoffHz(EvaluateRaw(elapsedSeconds));
}

/// <summary>
/// A parsed <c>Type 114</c> (<c>0x72</c>) per-clip filter/EQ object from <c>music_common.dat86.rel</c>.
/// </summary>
public sealed class ScoreFilterMod
{
    public byte Mode { get; init; }         // +0x05: 0 = LowPass, 1 = HighPass, 3 = 3rd filter/band
    public float MidiNote { get; init; }    // +0x08
    public float CutoffHz { get; init; }    // 440 * 2^((midiNote - 69) / 12)
    public float ResonanceRaw { get; init; } // +0x0C
    public float ResonanceQ { get; init; }  // 0.71 + 7.29 * clamp(res * 0.8, 0, 1)

    public static float MidiToHz(float midiNote) =>
        440f * MathF.Pow(2f, (midiNote - 69f) / 12f);

    public static float RawResonanceToQ(float raw) =>
        0.71f + 7.29f * Math.Clamp(raw * 0.8f, 0f, 1f);

    public static ScoreFilterMod? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16 || data[0] != 114)
            return null;

        float midi = BitConverter.Int32BitsToSingle((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4)));
        float res = BitConverter.Int32BitsToSingle((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4)));
        return new ScoreFilterMod
        {
            Mode = data[5],
            MidiNote = midi,
            CutoffHz = MidiToHz(midi),
            ResonanceRaw = res,
            ResonanceQ = RawResonanceToQ(res),
        };
    }
}
