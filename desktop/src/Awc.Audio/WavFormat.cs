using System.Buffers.Binary;

namespace Awc.Audio;

/// <summary>Shared RIFF container header writers for PCM16, IEEE float32, MS-ADPCM, and xWMA.</summary>
public static class WavFormat
{
    public const short FormatPcm = 0x0001;
    public const short FormatMsAdpcm = 0x0002;
    public const short FormatIeeeFloat = 0x0003;
    public const short FormatWmaV2 = 0x0161;

    public const int MsAdpcmHeaderSize = 78;
    public const int XwmaHeaderSize = 46;

    /// <summary>Standard 7 MS-ADPCM predictor coefficient pairs (RFC/WAVE spec).</summary>
    public static readonly (short Coeff1, short Coeff2)[] MsAdpcmCoefficients =
    [
        (256, 0),
        (512, -256),
        (0, 0),
        (192, 64),
        (240, 0),
        (460, -208),
        (392, -232),
    ];

    /// <summary>Header size in bytes: 44 for PCM16, 46 for IEEE float32 (18-byte fmt chunk).</summary>
    public static int HeaderSize(short formatTag) => formatTag == FormatIeeeFloat ? 46 : 44;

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
        bool isFloat = formatTag == FormatIeeeFloat;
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

    /// <summary>Writes a 78-byte RIFF/WAVE MS-ADPCM header with the 7 standard coefficient pairs.</summary>
    public static void WriteMsAdpcmHeader(
        Span<byte> hdr,
        short channels,
        int sampleRate,
        uint averageBytesPerSecond,
        ushort blockAlign,
        short bitsPerSample,
        ushort samplesPerBlock,
        uint dataBytes,
        uint extraBytes = 0)
    {
        if (hdr.Length < MsAdpcmHeaderSize)
        {
            throw new ArgumentException($"Buffer must be at least {MsAdpcmHeaderSize} bytes.", nameof(hdr));
        }

        // RIFF payload size = 4 ("WAVE") + 8 + 50 (fmt) + 8 + data + extra = 70 + data + extra.
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 70u + dataBytes + extraBytes);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..20], 50u);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], FormatMsAdpcm);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], channels);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[28..32], averageBytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[32..34], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], bitsPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[36..38], 32); // cbSize
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[38..40], samplesPerBlock);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[40..42], (ushort)MsAdpcmCoefficients.Length);
        int pos = 42;
        foreach (var (c1, c2) in MsAdpcmCoefficients)
        {
            BinaryPrimitives.WriteInt16LittleEndian(hdr.Slice(pos, 2), c1);
            BinaryPrimitives.WriteInt16LittleEndian(hdr.Slice(pos + 2, 2), c2);
            pos += 4;
        }

        "data"u8.CopyTo(hdr[70..74]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[74..78], dataBytes);
    }

    /// <summary>Writes a 46-byte RIFF/XWMA container header (WMAv2 format tag 0x0161, cbSize = 0).</summary>
    public static void WriteXwmaHeader(
        Span<byte> hdr,
        short channels,
        int sampleRate,
        uint averageBytesPerSecond,
        ushort blockAlign,
        short bitsPerSample,
        uint dataBytes,
        uint extraBytes = 0)
    {
        if (hdr.Length < XwmaHeaderSize)
        {
            throw new ArgumentException($"Buffer must be at least {XwmaHeaderSize} bytes.", nameof(hdr));
        }

        // RIFF payload size = 4 ("XWMA") + 8 + 18 (fmt) + 8 + data + extra = 38 + data + extra.
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 38u + dataBytes + extraBytes);
        "XWMA"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[16..20], 18u);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], FormatWmaV2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], channels);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[28..32], averageBytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[32..34], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], bitsPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[36..38], 0); // cbSize
        "data"u8.CopyTo(hdr[38..42]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[42..46], dataBytes);
    }
}
