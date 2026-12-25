namespace Awc.Core;

/// <summary>Shared Opus constants used by the neutral audio layer.</summary>
public static class AwcConstants
{
    public const int OpusSampleRate = 48_000;

    /// <summary>Standard Opus encoder delay in samples (OpusHead pre-skip).</summary>
    public const int OpusPreSkip = 312;
}
