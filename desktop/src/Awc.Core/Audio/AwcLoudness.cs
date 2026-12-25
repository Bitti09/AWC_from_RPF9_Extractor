using Awc.Core.Games;

namespace Awc.Core.Audio;

/// <summary>
/// Loudness helpers driven by the container's own fields (plan section 4): the headroom value
/// becomes a ReplayGain track gain, and the 0x76 / 0x36 peak becomes the track peak.
/// </summary>
public static class AwcLoudness
{
    /// <summary>REPLAYGAIN_TRACK_GAIN from the signed centibel headroom (gain = -headroom/100 dB).</summary>
    public static string? ReplayGainTrackGain(short headroom)
    {
        if (headroom == 0)
        {
            return null;
        }

        double db = -headroom / 100.0;
        return $"{(db >= 0 ? "+" : string.Empty)}{db.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} dB";
    }

    /// <summary>
    /// REPLAYGAIN_TRACK_PEAK from the entry's peak value, read as an IEEE float amplitude when that
    /// gives a sane value. The exact scale is one of the spec's open questions (plan 7b checks it on
    /// the original machine), so anything outside 0..8 is treated as "no usable peak".
    /// </summary>
    public static string? ReplayGainTrackPeak(IAudioEntry stream)
    {
        if (stream.Peak is { } p && IsSanePeak(p))
        {
            return FormatPeak(BitConverter.Int32BitsToSingle(unchecked((int)p)));
        }

        return null;
    }

    /// <summary>Writes the ReplayGain tags into <paramref name="tags"/> when the values exist.</summary>
    public static void ApplyReplayGain(IDictionary<string, string> tags, IAudioEntry stream, uint? filePeak = null)
    {
        string? gain = ReplayGainTrackGain(stream.Headroom);
        if (gain is not null)
        {
            tags["REPLAYGAIN_TRACK_GAIN"] = gain;
        }

        string? peak = ReplayGainTrackPeak(stream);
        if (peak is null && filePeak is { } raw && IsSanePeak(raw))
        {
            peak = FormatPeak(BitConverter.Int32BitsToSingle(unchecked((int)raw)));
        }

        if (peak is not null)
        {
            tags["REPLAYGAIN_TRACK_PEAK"] = peak;
        }
    }

    private static bool IsSanePeak(uint raw)
    {
        float f = BitConverter.Int32BitsToSingle(unchecked((int)raw));
        return float.IsFinite(f) && f > 0f && f <= 8f;
    }

    private static string FormatPeak(float f) => f.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
}
