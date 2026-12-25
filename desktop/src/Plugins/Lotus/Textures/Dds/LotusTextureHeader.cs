using System.Buffers.Binary;
using System.Text;

namespace Awc.Plugin.Lotus.Textures.Dds;

/// <summary>
/// Port of <c>lotus-utils-texture/src/header.rs</c>. Computes dimensions, payload size,
/// and serializes standard 128-byte DDS (+ optional 20-byte DX10) headers.
/// </summary>
public sealed class LotusTextureHeader
{
    public const int DdsMagicAndHeaderSize = 128; // "DDS " (4) + DDS_HEADER (124)
    public const int Dx10HeaderSize = 20;

    private const uint DdsdCaps = 0x1;
    private const uint DdsdHeight = 0x2;
    private const uint DdsdWidth = 0x4;
    private const uint DdsdPitch = 0x8;
    private const uint DdsdPixelFormat = 0x1000;
    private const uint DdpfAlphaPixels = 0x1;
    private const uint DdpfFourCc = 0x4;
    private const uint DdpfRgb = 0x40;
    private const uint DdsCapsTexture = 0x1000;

    public LotusRawTextureHeader Raw { get; }
    public LotusDdsFormat Format { get; }
    public uint Width { get; }
    public uint Height { get; }
    public int DataSize { get; }
    public bool UsesDx10 => Format is LotusDdsFormat.Bc6hUf16 or LotusDdsFormat.Bc7Unorm;

    public LotusTextureHeader(LotusRawTextureHeader raw)
    {
        Raw = raw;
        Format = LotusDdsFormatMap.Parse(raw.DdsFormatRaw);

        uint wr = Math.Max(1u, raw.WidthRatio);
        uint hr = Math.Max(1u, raw.HeightRatio);
        if (raw.WidthRatio > raw.HeightRatio)
        {
            Width = raw.MaxSideLength;
            Height = raw.MaxSideLength * hr / wr;
        }
        else
        {
            Width = raw.MaxSideLength * wr / hr;
            Height = raw.MaxSideLength;
        }

        uint blocksX = Math.Max(1u, Width >> 2);
        uint blocksY = Math.Max(1u, Height >> 2);
        DataSize = checked((int)(blocksX * blocksY * Format.BlockBytesPer4x4()));
    }

    public static LotusTextureHeader Parse(ReadOnlySpan<byte> data) =>
        new(LotusRawTextureHeader.Parse(data));

    public byte[] ToDdsHeaderBytes()
    {
        var buf = new byte[DdsMagicAndHeaderSize + (UsesDx10 ? Dx10HeaderSize : 0)];
        "DDS "u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 124u); // dwSize

        uint flags = DdsdCaps | DdsdHeight | DdsdWidth | DdsdPixelFormat;
        if (Format == LotusDdsFormat.Uncompressed)
        {
            flags |= DdsdPitch;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), Height);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), Width);
        if (Format == LotusDdsFormat.Uncompressed)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), Width * 4u);
        }

        // DDS_PIXELFORMAT at offset 76 (4 + 72)
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(76, 4), 32u);
        if (Format == LotusDdsFormat.Uncompressed)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(80, 4), DdpfRgb | DdpfAlphaPixels);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(88, 4), 32u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(92, 4), 0x00FF0000u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(96, 4), 0x0000FF00u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(100, 4), 0x000000FFu);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(104, 4), 0xFF000000u);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(80, 4), DdpfFourCc);
            Encoding.ASCII.GetBytes(Format.FourCc()!).CopyTo(buf.AsSpan(84, 4));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(108, 4), DdsCapsTexture);

        if (UsesDx10)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(128, 4), Format.DxgiFormat());
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(132, 4), 3u); // D3D10_RESOURCE_DIMENSION_TEXTURE2D
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(136, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(140, 4), 1u); // arraySize
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(144, 4), 0u); // alphaMode
        }

        return buf;
    }
}
