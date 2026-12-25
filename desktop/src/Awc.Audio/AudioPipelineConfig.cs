using SoundFlow.Enums;
using SoundFlow.Structs;
using Awc.Core.Audio;

namespace Awc.Audio;

/// <summary>
/// Configuration for the native 32-bit float, 48 kHz stereo SoundFlow + Concentus audio pipeline.
/// FFmpeg is only invoked externally for optional format conversion (MP3/FLAC).
/// </summary>
public sealed record AudioPipelineConfig(
    int SampleRate = 48_000,
    int Channels = 2,
    int LatencyMilliseconds = 60)
{
    public const int DefaultSampleRate = 48_000;
    public const int DefaultChannels = 2;
    public const int StandardOpusPreSkip = Awc.Core.AwcConstants.OpusPreSkip;

    public AudioFormat ToAudioFormat() => new()
    {
        Format = SampleFormat.F32,
        Channels = Channels,
        Layout = AudioFormat.GetLayoutFromChannels(Channels),
        SampleRate = SampleRate,
    };

    /// <summary>
    /// Converts an AWC headroom value (millibels, e.g. 0x48 / 0x76 chunk) to a linear float gain multiplier,
    /// matching OpusHead Q7.8 output_gain semantics.
    /// </summary>
    public static float HeadroomToLinearGain(short headroom)
    {
        short q78 = Awc.Core.Audio.OggOpusWriter.HeadroomToOpusGain(headroom);
        return OpusGainQ78ToLinear(q78);
    }

    /// <summary>
    /// Converts a signed Q7.8 dB OpusHead output_gain value to a linear amplitude multiplier.
    /// </summary>
    public static float OpusGainQ78ToLinear(short outputGainQ78)
    {
        if (outputGainQ78 == 0)
        {
            return 1.0f;
        }

        double db = outputGainQ78 / 256.0;
        return (float)Math.Pow(10.0, db / 20.0);
    }
}
