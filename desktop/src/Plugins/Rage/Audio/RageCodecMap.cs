using Awc.Audio;
using Awc.Core.Games;

namespace Awc.Plugin.Rage;

/// <summary>Maps RAGE ADAT codec bytes onto the neutral codec families.</summary>
public static class RageCodecMap
{
    public static AudioCodec ToAudioCodec(byte codec) => codec switch
    {
        0x00 or 0x01 => AudioCodec.Pcm16,
        0x02 => AudioCodec.PcmFloat32,
        0x05 => AudioCodec.Xma2,
        0x07 => AudioCodec.Mpeg,
        0x08 => AudioCodec.Vorbis,
        0x0B or 0x0D => AudioCodec.Opus,
        0x0C or 0x10 => AudioCodec.Dsp,
        0x0F => AudioCodec.Atrac9,
        0x11 => AudioCodec.MsAdpcm,
        _ => AudioCodec.Unknown,
    };

    public static AwcCodecSupport Support(byte codec, string? ffmpeg = null) =>
        AwcCodecs.Support(ToAudioCodec(codec), ffmpeg);

    public static PcmSampleFormat? PcmFormat(byte codec) => codec switch
    {
        0x00 or 0x01 => PcmSampleFormat.S16Le,
        0x02 => PcmSampleFormat.F32Le,
        _ => null,
    };
}
