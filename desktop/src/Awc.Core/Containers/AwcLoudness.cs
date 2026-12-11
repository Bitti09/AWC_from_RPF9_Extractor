using System.Buffers.Binary;

namespace Awc.Core.Containers;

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
    /// REPLAYGAIN_TRACK_PEAK from the stream's peak sources: the 0x76 peak (24-byte form) or the
    /// first u32 of a kept 0x36 peak chunk, read as an IEEE float amplitude when that gives a
    /// sane value. The exact scale is one of the spec's open questions (plan 7b checks it on the
    /// original machine), so anything outside 0..8 is treated as "no usable peak".
    /// </summary>
    public static string? ReplayGainTrackPeak(AwcStream stream)
    {
        if (stream.Peak is { } p && IsSanePeak(p))
        {
            return FormatPeak(BitConverter.Int32BitsToSingle(unchecked((int)p)));
        }

        var chunk36 = stream.RawChunks.FirstOrDefault(c => c.Type == 0x36);
        if (chunk36 is { Data.Length: >= 4 })
        {
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(chunk36.Data);
            if (IsSanePeak(raw))
            {
                return FormatPeak(BitConverter.Int32BitsToSingle(unchecked((int)raw)));
            }
        }

        return null;
    }

    /// <summary>Writes the ReplayGain tags into <paramref name="tags"/> when the values exist.</summary>
    public static void ApplyReplayGain(IDictionary<string, string> tags, AwcStream stream, IEnumerable<AwcRawChunk>? fileChunks = null)
    {
        string? gain = ReplayGainTrackGain(stream.Headroom);
        if (gain is not null)
        {
            tags["REPLAYGAIN_TRACK_GAIN"] = gain;
        }

        string? peak = ReplayGainTrackPeak(stream);
        if (peak is null && fileChunks is not null)
        {
            var chunk36 = fileChunks.FirstOrDefault(c => c.Type == 0x36);
            if (chunk36 is { Data.Length: >= 4 })
            {
                uint raw = BinaryPrimitives.ReadUInt32LittleEndian(chunk36.Data);
                if (IsSanePeak(raw))
                {
                    peak = FormatPeak(BitConverter.Int32BitsToSingle(unchecked((int)raw)));
                }
            }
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
