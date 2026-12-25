namespace Awc.Audio;

/// <summary>
/// Shared transparent, continuous, stereo-linked soft-ceiling limiter.
/// Audio at or below <paramref name="limit"/> is passed through bit-exactly;
/// peaks above <paramref name="limit"/> are reduced with the same gain factor on both L and R
/// so the stereo image never shifts.
/// </summary>
public static class AudioLimiter
{
    public const float DefaultCeiling = 0.95f;

    public static void ApplyStereoLinkedCeiling(Span<float> interleavedStereo, float limit = DefaultCeiling)
    {
        float headroom = 1.0f - limit;
        if (headroom <= 1e-6f) return;
        float invHeadroom = 1.0f / headroom;

        int end = interleavedStereo.Length & ~1;
        for (int i = 0; i < end; i += 2)
        {
            float l = interleavedStereo[i];
            float r = interleavedStereo[i + 1];
            float peak = MathF.Max(MathF.Abs(l), MathF.Abs(r));
            if (peak > limit)
            {
                float limited = limit + headroom * MathF.Tanh((peak - limit) * invHeadroom);
                float g = limited / peak;
                interleavedStereo[i] = l * g;
                interleavedStereo[i + 1] = r * g;
            }
        }
    }
}
