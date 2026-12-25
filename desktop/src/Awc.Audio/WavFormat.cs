using System.Buffers.Binary;

namespace Awc.Audio;

/// <summary>Shared RIFF/WAV header layout for the native writers (PCM16 and IEEE float32).</summary>
internal static class WavFormat
{
    /// <summary>Header size in bytes: 44 for PCM16, 46 for IEEE float32 (18-byte fmt chunk).</summary>
    public static int HeaderSize(short formatTag) => formatTag == 3 ? 46 : 44;

    public static void WriteHeader(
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
            BinaryPrimitives.WriteInt16LittleEndian(hdr[36..38], 0); // cbSize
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
