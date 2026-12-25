using Awc.Core.Games;

namespace Awc.Audio;

/// <summary>Whether a stream's codec can be played / exported on this machine.</summary>
public enum AwcCodecSupport
{
    /// <summary>Native support, no external tool needed.</summary>
    Supported,

    /// <summary>The codec decodes only through FFmpeg, which was not found.</summary>
    NeedsFfmpeg,

    /// <summary>No decoder for this codec.</summary>
    Unsupported,
}

/// <summary>
/// Codec support matrix for the AWC codecs (plan 3b): Opus and the raw PCM codecs are native,
/// XMA2 decodes through FFmpeg, everything else is unsupported.
/// </summary>
public static class AwcCodecs
{
    public static AwcCodecSupport Support(AudioCodec codec, string? ffmpeg = null) => codec switch
    {
        AudioCodec.Pcm16 => AwcCodecSupport.Supported,
        AudioCodec.PcmFloat32 => AwcCodecSupport.Supported,
        AudioCodec.Opus => AwcCodecSupport.Supported,
        AudioCodec.Xma2 or AudioCodec.MsAdpcm or AudioCodec.Xwma =>
            ffmpeg is null ? AwcCodecSupport.NeedsFfmpeg : AwcCodecSupport.Supported,
        _ => AwcCodecSupport.Unsupported,
    };

    public static AwcCodecSupport Support(IAudioEntry entry, string? ffmpeg = null) => Support(entry.Codec, ffmpeg);

    /// <summary>The sample encoding behind a raw PCM codec, or null for non-PCM codecs.</summary>
    public static PcmSampleFormat? PcmFormat(AudioCodec codec) => codec switch
    {
        AudioCodec.Pcm16 => PcmSampleFormat.S16Le,
        AudioCodec.PcmFloat32 => PcmSampleFormat.F32Le,
        _ => null,
    };
}

/// <summary>
/// Lossless WAV export for the raw PCM streams: PCM16 goes to 16-bit WAV and Float32 to 32-bit
/// float WAV with the sample bytes copied 1:1 from the <c>0x55</c> chunk — no decode, no resample,
/// no upmix. FLAC / MP3 are converted from the exact WAV by FFmpeg.
/// </summary>
public static class AwcPcmExporter
{
    public static double WriteLosslessWav(
        string outputPath,
        ReadOnlySpan<byte> samples,
        PcmSampleFormat format,
        int channels,
        int sampleRate,
        IReadOnlyDictionary<string, string>? tags = null,
        byte[]? cueChunks = null,
        byte[]? smplChunk = null,
        string? coverArtPath = null)
    {
        short bits = format == PcmSampleFormat.S16Le ? (short)16 : (short)32;
        short formatTag = format == PcmSampleFormat.S16Le ? (short)1 : (short)3; // PCM / IEEE float
        short blockAlign = (short)(channels * (bits / 8));
        long dataBytes = samples.Length;

        byte[]? infoChunk = AwcExportMetadata.BuildWavInfoChunk(tags);
        byte[]? id3Chunk = AwcExportMetadata.BuildId3Chunk(tags, coverArtPath);
        int extraBytes = (infoChunk?.Length ?? 0) + (id3Chunk?.Length ?? 0) + (cueChunks?.Length ?? 0) + (smplChunk?.Length ?? 0);
        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var header = new byte[WavFormat.HeaderSize(formatTag)];
        WavFormat.WriteHeader(header, formatTag, (short)channels, sampleRate, bits, blockAlign,
            (uint)Math.Min(uint.MaxValue - 36, dataBytes), (uint)extraBytes);
        fs.Write(header);
        var tmp = new byte[1 << 20];
        int at = 0;
        while (at < samples.Length)
        {
            int n = Math.Min(tmp.Length, samples.Length - at);
            samples.Slice(at, n).CopyTo(tmp);
            fs.Write(tmp, 0, n);
            at += n;
        }

        if (smplChunk is not null)
        {
            fs.Write(smplChunk);
        }

        if (cueChunks is not null)
        {
            fs.Write(cueChunks);
        }

        if (infoChunk is not null)
        {
            fs.Write(infoChunk);
        }

        if (id3Chunk is not null)
        {
            fs.Write(id3Chunk);
        }

        return dataBytes / (double)(blockAlign * Math.Max(1, sampleRate));
    }
}
