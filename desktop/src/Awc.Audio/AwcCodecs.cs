using System.Buffers.Binary;
using System.Text;
using Awc.Core.Containers;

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
    public static AwcCodecSupport Support(byte codec, string? ffmpeg = null) => codec switch
    {
        0x00 => AwcCodecSupport.Supported,      // PCM16 LE — native provider + lossless export
        0x02 => AwcCodecSupport.Supported,      // Float32 LE — native provider + lossless export
        0x0B => AwcCodecSupport.Supported,      // Opus — native packets + bit-exact Ogg export
        0x05 => ffmpeg is null ? AwcCodecSupport.NeedsFfmpeg : AwcCodecSupport.Supported,
        _ => AwcCodecSupport.Unsupported,
    };

    public static AwcCodecSupport Support(AwcStream stream, string? ffmpeg = null) => Support(stream.Codec, ffmpeg);

    /// <summary>The sample encoding behind a raw PCM codec id, or null for non-PCM codecs.</summary>
    public static PcmSampleFormat? PcmFormat(byte codec) => codec switch
    {
        0x00 => PcmSampleFormat.S16Le,
        0x02 => PcmSampleFormat.F32Le,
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
        var header = new byte[formatTag == 3 ? 48 : 44];
        WriteWavHeader(header, formatTag, (short)channels, sampleRate, bits, blockAlign,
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

    /// <summary>RIFF LIST/INFO chunk with the export tags (same mapping as <see cref="WavWriter"/>).</summary>
    private static byte[]? BuildInfoChunk(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null) return null;
        var infos = new List<(string FourCC, string Value)>();
        foreach (var (key, value) in tags)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            string fourcc = key.ToUpperInvariant() switch
            {
                "TITLE" => "INAM",
                "ARTIST" => "IART",
                "ALBUM" => "IPRD",
                "TRACKNUMBER" => "ITRK",
                "COMMENT" => "ICMT",
                "GENRE" => "IGNR",
                "DATE" or "YEAR" => "ICRD",
                _ => string.Empty,
            };
            if (fourcc.Length == 4) infos.Add((fourcc, value));
        }
        if (infos.Count == 0) return null;

        int size = 12;
        foreach (var (_, value) in infos)
        {
            int len = Encoding.UTF8.GetByteCount(value) + 1;
            size += 8 + len + (len & 1);
        }

        byte[] buf = new byte[size];
        Encoding.ASCII.GetBytes("LIST").CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)(size - 8));
        Encoding.ASCII.GetBytes("INFO").CopyTo(buf, 8);
        int pos = 12;
        foreach (var (fourcc, value) in infos)
        {
            Encoding.ASCII.GetBytes(fourcc).CopyTo(buf, pos);
            int len = Encoding.UTF8.GetByteCount(value) + 1;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4), (uint)len);
            pos += 8;
            pos += Encoding.UTF8.GetBytes(value, buf.AsSpan(pos));
            buf[pos++] = 0;
            if ((len & 1) != 0) buf[pos++] = 0;
        }

        return buf;
    }

    private static void WriteWavHeader(
        Span<byte> hdr,
        short formatTag,
        short channels,
        int sampleRate,
        short bitsPerSample,
        short blockAlign,
        uint dataBytes,
        uint extraBytes = 0)
    {
        bool isFloat = formatTag == 3;
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], (uint)((isFloat ? 38 : 36) + dataBytes + extraBytes));
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..20], isFloat ? 18u : 16u);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], formatTag);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], channels);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[28..32], sampleRate * blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], bitsPerSample);
        if (isFloat)
        {
            BinaryPrimitives.WriteInt16LittleEndian(hdr[36..38], 0); // cbSize (float extensible minimum)
            "data"u8.CopyTo(hdr[40..44]);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[44..48], dataBytes);
        }
        else
        {
            "data"u8.CopyTo(hdr[36..40]);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[40..44], dataBytes);
        }
    }
}
