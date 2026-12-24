using System.Buffers.Binary;
using System.Text;
using SoundFlow.Interfaces;

namespace Awc.Audio;

/// <summary>
/// Pure C# native WAV exporter (16-bit PCM or 32-bit IEEE float, 48 kHz stereo) reading directly
/// from any <see cref="ISoundDataProvider"/> with zero external dependencies.
/// Optional tags are written as a RIFF LIST/INFO chunk (the same tags FFmpeg's WAV muxer
/// writes for the Python tool's tagged WAV exports).
/// </summary>
public static class WavWriter
{
    public static double WritePcm16(
        ISoundDataProvider provider,
        string outputPath,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default)
        => WritePcm16(provider, outputPath, null, progress, cancellationToken);

    public static double WritePcm16(
        ISoundDataProvider provider,
        string outputPath,
        IReadOnlyDictionary<string, string>? tags,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Write(provider, outputPath, WriteFloat32: false, tags, progress, cancellationToken);
    }

    /// <summary>
    /// Native 32-bit IEEE float WAV export (the pipeline's own sample format — no quantization at
    /// all), reading directly from any <see cref="ISoundDataProvider"/>. This is the default WAV
    /// format (plan section 4).
    /// </summary>
    public static double WriteFloat32(
        ISoundDataProvider provider,
        string outputPath,
        Action<double>? progress,
        CancellationToken cancellationToken)
        => WriteFloat32(provider, outputPath, null, progress, cancellationToken);

    public static double WriteFloat32(
        ISoundDataProvider provider,
        string outputPath,
        IReadOnlyDictionary<string, string>? tags = null,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default,
        byte[]? extraChunks = null,
        string? coverArtPath = null)
    {
        return Write(provider, outputPath, WriteFloat32: true, tags, progress, cancellationToken, extraChunks, coverArtPath);
    }

    private static double Write(
        ISoundDataProvider provider,
        string outputPath,
        bool WriteFloat32,
        IReadOnlyDictionary<string, string>? tags,
        Action<double>? progress,
        CancellationToken cancellationToken,
        byte[]? extraChunks = null,
        string? coverArtPath = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        if (provider.CanSeek)
        {
            provider.Seek(0);
        }

        int sampleRate = provider.SampleRate;
        const short channels = 2;
        short bitsPerSample = WriteFloat32 ? (short)32 : (short)16;
        short formatTag = WriteFloat32 ? (short)3 : (short)1;
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int headerSize = WriteFloat32 ? 46 : 44;

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> header = stackalloc byte[headerSize];
        fs.Write(header); // placeholder

        var floatBuf = new float[8192];
        var outBuf = new byte[floatBuf.Length * (bitsPerSample / 8)];
        long totalSamples = 0;
        long expected = Math.Max(1, provider.Length);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int got = provider.ReadBytes(floatBuf);
            if (got <= 0)
            {
                break;
            }

            if (WriteFloat32)
            {
                for (int i = 0; i < got; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(outBuf.AsSpan(i * 4, 4), floatBuf[i]);
                }
            }
            else
            {
                for (int i = 0; i < got; i++)
                {
                    float clamped = Math.Clamp(floatBuf[i], -1.0f, 1.0f);
                    short s16 = (short)Math.Round(clamped * 32767.0f);
                    BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(i * 2, 2), s16);
                }
            }

            fs.Write(outBuf, 0, got * (bitsPerSample / 8));
            totalSamples += got;
            progress?.Invoke(Math.Min(1.0, totalSamples / (double)expected));
        }

        uint dataBytes = (uint)Math.Min(uint.MaxValue - 36, totalSamples * (bitsPerSample / 8));
        byte[]? infoChunk = AwcExportMetadata.BuildWavInfoChunk(tags);
        byte[]? id3Chunk = AwcExportMetadata.BuildId3Chunk(tags, coverArtPath);
        int extraBytes = (infoChunk?.Length ?? 0) + (id3Chunk?.Length ?? 0) + (extraChunks?.Length ?? 0);
        if (extraChunks is not null)
        {
            fs.Write(extraChunks); // cue  + LIST/adtl + smpl chunks (built by the caller)
        }

        if (infoChunk is not null)
        {
            fs.Write(infoChunk);
        }

        if (id3Chunk is not null)
        {
            fs.Write(id3Chunk);
        }

        WriteWavHeader(header, formatTag, channels, sampleRate, bitsPerSample, blockAlign, dataBytes,
            (uint)extraBytes);
        fs.Seek(0, SeekOrigin.Begin);
        fs.Write(header[..headerSize]);

        return totalSamples / (2.0 * sampleRate);
    }

    /// <summary>RIFF LIST/INFO chunk with the export tags (FFmpeg's WAV muxer writes the same one).</summary>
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

        // "LIST" (4) + size (4) + "INFO" (4) + per entry: fourcc (4) + len (4) + text + NUL + pad
        int size = 12;
        foreach (var (_, value) in infos)
        {
            int len = System.Text.Encoding.UTF8.GetByteCount(value) + 1;
            size += 8 + len + (len & 1);
        }

        byte[] buf = new byte[size];
        System.Text.Encoding.ASCII.GetBytes("LIST").CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)(size - 8));
        System.Text.Encoding.ASCII.GetBytes("INFO").CopyTo(buf, 8);
        int pos = 12;
        foreach (var (fourcc, value) in infos)
        {
            System.Text.Encoding.ASCII.GetBytes(fourcc).CopyTo(buf, pos);
            int len = System.Text.Encoding.UTF8.GetByteCount(value) + 1;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4), (uint)len);
            pos += 8;
            pos += System.Text.Encoding.UTF8.GetBytes(value, buf.AsSpan(pos));
            buf[pos++] = 0; // NUL terminator
            if ((len & 1) != 0) buf[pos++] = 0; // pad to even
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
            BinaryPrimitives.WriteInt16LittleEndian(hdr[36..38], 0); // cbSize (float minimum extensible)
            "data"u8.CopyTo(hdr[38..42]);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[42..46], dataBytes);
        }
        else
        {
            "data"u8.CopyTo(hdr[36..40]);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr[40..44], dataBytes);
        }
    }
}
