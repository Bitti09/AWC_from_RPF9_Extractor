using BCnEncoder.Shared;

namespace Awc.Plugin.Lotus.Textures.Dds;

public enum LotusDdsFormat
{
    Bc1Unorm,
    Bc2Unorm,
    Bc3Unorm,
    Bc4Unorm,
    Bc5Unorm,
    Bc6hUf16,
    Bc7Unorm,
    Uncompressed,
}

public static class LotusDdsFormatMap
{
    public static LotusDdsFormat Parse(byte raw) => raw switch
    {
        0x00 or 0x01 => LotusDdsFormat.Bc1Unorm,
        0x02 => LotusDdsFormat.Bc2Unorm,
        0x03 => LotusDdsFormat.Bc3Unorm,
        0x06 => LotusDdsFormat.Bc4Unorm,
        0x07 => LotusDdsFormat.Bc5Unorm,
        0x0A => LotusDdsFormat.Uncompressed,
        0x22 => LotusDdsFormat.Bc7Unorm,
        0x23 => LotusDdsFormat.Bc6hUf16,
        _ => throw new NotSupportedException($"Unknown Lotus DDS format byte 0x{raw:X2}."),
    };

    /// <summary>Matches lotus-utils-texture's block-scaled bpp table (used in size calculation).</summary>
    public static uint BlockBytesPer4x4(this LotusDdsFormat format) => format switch
    {
        LotusDdsFormat.Bc1Unorm or LotusDdsFormat.Bc4Unorm => 8u,
        LotusDdsFormat.Bc2Unorm or LotusDdsFormat.Bc3Unorm or LotusDdsFormat.Bc5Unorm
            or LotusDdsFormat.Bc6hUf16 or LotusDdsFormat.Bc7Unorm => 16u,
        LotusDdsFormat.Uncompressed => 64u,
        _ => 16u,
    };

    public static uint DxgiFormat(this LotusDdsFormat format) => format switch
    {
        LotusDdsFormat.Bc1Unorm => 71u,   // BC1_UNORM
        LotusDdsFormat.Bc2Unorm => 74u,   // BC2_UNORM
        LotusDdsFormat.Bc3Unorm => 77u,   // BC3_UNORM
        LotusDdsFormat.Bc4Unorm => 80u,   // BC4_UNORM
        LotusDdsFormat.Bc5Unorm => 83u,   // BC5_UNORM
        LotusDdsFormat.Bc6hUf16 => 95u,   // BC6H_UF16
        LotusDdsFormat.Bc7Unorm => 98u,   // BC7_UNORM
        LotusDdsFormat.Uncompressed => 28u, // R8G8B8A8_UNORM
        _ => 98u,
    };

    public static string? FourCc(this LotusDdsFormat format) => format switch
    {
        LotusDdsFormat.Bc1Unorm => "DXT1",
        LotusDdsFormat.Bc2Unorm => "DXT3",
        LotusDdsFormat.Bc3Unorm => "DXT5",
        LotusDdsFormat.Bc4Unorm => "ATI1",
        LotusDdsFormat.Bc5Unorm => "ATI2",
        LotusDdsFormat.Bc6hUf16 or LotusDdsFormat.Bc7Unorm => "DX10",
        LotusDdsFormat.Uncompressed => null,
        _ => null,
    };

    public static CompressionFormat? ToBcnFormat(this LotusDdsFormat format) => format switch
    {
        LotusDdsFormat.Bc1Unorm => CompressionFormat.Bc1WithAlpha,
        LotusDdsFormat.Bc2Unorm => CompressionFormat.Bc2,
        LotusDdsFormat.Bc3Unorm => CompressionFormat.Bc3,
        LotusDdsFormat.Bc4Unorm => CompressionFormat.Bc4,
        LotusDdsFormat.Bc5Unorm => CompressionFormat.Bc5,
        LotusDdsFormat.Bc7Unorm => CompressionFormat.Bc7,
        LotusDdsFormat.Uncompressed => CompressionFormat.Rgba,
        _ => null,
    };
}
