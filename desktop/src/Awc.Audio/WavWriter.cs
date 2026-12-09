using System.Buffers.Binary;
using SoundFlow.Interfaces;

namespace Awc.Audio;

/// <summary>
/// Pure C# native WAV exporter (16-bit PCM or 32-bit IEEE float, 48 kHz stereo) reading directly
/// from any <see cref="ISoundDataProvider"/> with zero external dependencies.
/// </summary>
public static class WavWriter
{
    public static double WritePcm16(
        ISoundDataProvider provider,
        string outputPath,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        if (provider.CanSeek)
        {
            provider.Seek(0);
        }

        int sampleRate = provider.SampleRate;
        const short channels = 2;
        const short bitsPerSample = 16;
        const short blockAlign = channels * (bitsPerSample / 8);

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> header = stackalloc byte[44];
        fs.Write(header); // placeholder

        var floatBuf = new float[8192];
        var pcmBuf = new byte[floatBuf.Length * 2];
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

            for (int i = 0; i < got; i++)
            {
                float clamped = Math.Clamp(floatBuf[i], -1.0f, 1.0f);
                short s16 = (short)Math.Round(clamped * 32767.0f);
                BinaryPrimitives.WriteInt16LittleEndian(pcmBuf.AsSpan(i * 2, 2), s16);
            }

            fs.Write(pcmBuf, 0, got * 2);
            totalSamples += got;
            progress?.Invoke(Math.Min(1.0, totalSamples / (double)expected));
        }

        uint dataBytes = (uint)Math.Min(uint.MaxValue - 36, totalSamples * 2L);
        WriteWavHeader(header, formatTag: 1, channels, sampleRate, bitsPerSample, blockAlign, dataBytes);
        fs.Seek(0, SeekOrigin.Begin);
        fs.Write(header);

        return totalSamples / (2.0 * sampleRate);
    }

    private static void WriteWavHeader(
        Span<byte> hdr,
        short formatTag,
        short channels,
        int sampleRate,
        short bitsPerSample,
        short blockAlign,
        uint dataBytes)
    {
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], formatTag);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], channels);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[28..32], sampleRate * blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], bitsPerSample);
        "data"u8.CopyTo(hdr[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[40..44], dataBytes);
    }
}
