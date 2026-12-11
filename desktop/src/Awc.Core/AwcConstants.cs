namespace Awc.Core;

public static class AwcConstants
{
    public const uint TrackIdEventHash = 0xA6D93246;
    public const uint StreamIdMask = 0x1FFFFFFFu;
    public const byte OpusCodecId = 0x0B;
    public const int OpusSampleRate = 48_000;

    /// <summary>Standard Opus encoder delay in samples (OpusHead pre-skip).</summary>
    public const int OpusPreSkip = 312;
}
