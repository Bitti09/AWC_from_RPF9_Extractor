using Awc.Core.Games;

namespace Awc.Audio;

/// <summary>Whether a stream's codec can be played / exported on this machine.</summary>
public enum AwcCodecSupport
{
    /// <summary>Native support, no external tool needed.</summary>
    Supported,

    /// <summary>The codec decodes only through FFmpeg, which was not found.</summary>
    NeedsFfmpeg,

    /// <summary>The entry requires a user-provided Oodle library to decompress.</summary>
    NeedsOodle,

    /// <summary>No decoder for this codec.</summary>
    Unsupported,
}

/// <summary>
/// Codec support matrix for all game plugins: Opus and raw PCM codecs are native,
/// XMA2 / MS-ADPCM / xWMA decode through FFmpeg, everything else is unsupported.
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

    public static AwcCodecSupport Support(IAudioEntry entry, string? ffmpeg = null) =>
        entry.RequiresOodle ? AwcCodecSupport.NeedsOodle : Support(entry.Codec, ffmpeg);

    /// <summary>The sample encoding behind a raw PCM codec, or null for non-PCM codecs.</summary>
    public static PcmSampleFormat? PcmFormat(AudioCodec codec) => codec switch
    {
        AudioCodec.Pcm16 => PcmSampleFormat.S16Le,
        AudioCodec.PcmFloat32 => PcmSampleFormat.F32Le,
        _ => null,
    };
}

/// <summary>
/// Lossless WAV / RIFF container wrapper for raw PCM, MS-ADPCM, and xWMA streams.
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
        short formatTag = format == PcmSampleFormat.S16Le ? WavFormat.FormatPcm : WavFormat.FormatIeeeFloat;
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
        WriteChunks(fs, samples);

        if (smplChunk is not null) fs.Write(smplChunk);
        if (cueChunks is not null) fs.Write(cueChunks);
        if (infoChunk is not null) fs.Write(infoChunk);
        if (id3Chunk is not null) fs.Write(id3Chunk);

        return dataBytes / (double)(blockAlign * Math.Max(1, sampleRate));
    }

    /// <summary>
    /// Wraps raw container audio bytes (PCM16, Float32, MS-ADPCM, or xWMA) in a valid RIFF file
    /// using the shared <see cref="WavFormat"/> header writers.
    /// </summary>
    public static byte[] BuildWrappedContainer(AudioCodec codec, IAudioEntry entry, ReadOnlySpan<byte> payload)
    {
        var fmt = entry.StreamFormat;
        uint dataLen = checked((uint)payload.Length);
        short channels = (short)Math.Max(1, entry.Channels);
        int sampleRate = Math.Max(1, entry.SampleRate);
        short bits = fmt.BitsPerSample > 0
            ? fmt.BitsPerSample
            : codec == AudioCodec.PcmFloat32 ? (short)32 : (short)16;
        ushort blockAlign = fmt.BlockAlign > 0
            ? fmt.BlockAlign
            : (ushort)(channels * (bits / 8));
        uint avgBytes = fmt.AverageBytesPerSecond > 0
            ? fmt.AverageBytesPerSecond
            : (uint)(sampleRate * blockAlign);

        byte[] header;
        switch (codec)
        {
            case AudioCodec.Pcm16:
                header = new byte[WavFormat.HeaderSize(WavFormat.FormatPcm)];
                WavFormat.WriteHeader(header, WavFormat.FormatPcm, channels, sampleRate, bits, (short)blockAlign, dataLen);
                break;
            case AudioCodec.PcmFloat32:
                header = new byte[WavFormat.HeaderSize(WavFormat.FormatIeeeFloat)];
                WavFormat.WriteHeader(header, WavFormat.FormatIeeeFloat, channels, sampleRate, bits, (short)blockAlign, dataLen);
                break;
            case AudioCodec.MsAdpcm:
                header = new byte[WavFormat.MsAdpcmHeaderSize];
                WavFormat.WriteMsAdpcmHeader(header, channels, sampleRate, avgBytes, blockAlign, bits, fmt.SamplesPerBlock, dataLen);
                break;
            case AudioCodec.Xwma:
                header = new byte[WavFormat.XwmaHeaderSize];
                WavFormat.WriteXwmaHeader(header, channels, sampleRate, avgBytes, blockAlign, bits, dataLen);
                break;
            default:
                throw new NotSupportedException($"RIFF container wrapping is not supported for codec {codec}.");
        }

        var result = new byte[header.Length + payload.Length];
        header.CopyTo(result, 0);
        payload.CopyTo(result.AsSpan(header.Length));
        return result;
    }

    public static void WriteWrappedContainer(string outputPath, AudioCodec codec, IAudioEntry entry, ReadOnlySpan<byte> payload)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        File.WriteAllBytes(outputPath, BuildWrappedContainer(codec, entry, payload));
    }

    private static void WriteChunks(FileStream fs, ReadOnlySpan<byte> samples)
    {
        var tmp = new byte[1 << 20];
        int at = 0;
        while (at < samples.Length)
        {
            int n = Math.Min(tmp.Length, samples.Length - at);
            samples.Slice(at, n).CopyTo(tmp);
            fs.Write(tmp, 0, n);
            at += n;
        }
    }
}
