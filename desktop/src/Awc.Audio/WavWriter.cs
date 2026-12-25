using System.Buffers.Binary;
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
        int headerSize = WavFormat.HeaderSize(formatTag);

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

        WavFormat.WriteHeader(header, formatTag, channels, sampleRate, bitsPerSample, blockAlign, dataBytes,
            (uint)extraBytes);
        fs.Seek(0, SeekOrigin.Begin);
        fs.Write(header[..headerSize]);

        return totalSamples / (2.0 * sampleRate);
    }
}
