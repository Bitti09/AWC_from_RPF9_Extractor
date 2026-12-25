using System.Buffers.Binary;
using System.Text;
using Awc.Plugin.Lotus.Textures.Dds;
using Xunit;

namespace Awc.Tests;

public sealed class LotusTextureTests
{
    private static byte[] BuildRawTextureHeader(
        uint fileType,
        byte ddsFormat,
        ushort widthRatio,
        ushort heightRatio,
        uint maxSide,
        byte fCount = 0)
    {
        using var ms = new MemoryStream();
        Span<byte> u32 = stackalloc byte[4];
        Span<byte> u16 = stackalloc byte[2];

        ms.Write(new byte[16]); // hash
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0); ms.Write(u32); // merged_file_count = 0
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0); ms.Write(u32); // arguments_length = 0
        BinaryPrimitives.WriteUInt32LittleEndian(u32, fileType); ms.Write(u32);
        ms.WriteByte(0); // unknown1
        ms.WriteByte(fCount);
        ms.WriteByte(0); // unknown2
        ms.WriteByte(ddsFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0); ms.Write(u32); // mip_map_count = 0
        BinaryPrimitives.WriteUInt16LittleEndian(u16, widthRatio); ms.Write(u16);
        BinaryPrimitives.WriteUInt16LittleEndian(u16, heightRatio); ms.Write(u16);
        BinaryPrimitives.WriteUInt16LittleEndian(u16, 0); ms.Write(u16);
        BinaryPrimitives.WriteUInt16LittleEndian(u16, 0); ms.Write(u16);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, maxSide); ms.Write(u32);
        return ms.ToArray();
    }

    [Fact]
    public void LotusTextureHeader_ParsesBc1AndBc7Dx10Headers()
    {
        byte[] bc1Raw = BuildRawTextureHeader((uint)LotusTextureKind.DiffuseEmissionTint, 0x00, 2, 1, 512);
        var bc1 = LotusTextureHeader.Parse(bc1Raw);
        Assert.Equal(512u, bc1.Width);
        Assert.Equal(256u, bc1.Height);
        Assert.Equal(LotusDdsFormat.Bc1Unorm, bc1.Format);
        Assert.False(bc1.UsesDx10);
        byte[] bc1Dds = bc1.ToDdsHeaderBytes();
        Assert.Equal(LotusTextureHeader.DdsMagicAndHeaderSize, bc1Dds.Length);
        Assert.Equal("DDS ", Encoding.ASCII.GetString(bc1Dds.AsSpan(0, 4)));
        Assert.Equal("DXT1", Encoding.ASCII.GetString(bc1Dds.AsSpan(84, 4)));

        byte[] bc7Raw = BuildRawTextureHeader((uint)LotusTextureKind.NormalMap, 0x22, 1, 1, 256);
        var bc7 = LotusTextureHeader.Parse(bc7Raw);
        Assert.True(bc7.UsesDx10);
        byte[] bc7Dds = bc7.ToDdsHeaderBytes();
        Assert.Equal(LotusTextureHeader.DdsMagicAndHeaderSize + LotusTextureHeader.Dx10HeaderSize, bc7Dds.Length);
        Assert.Equal("DX10", Encoding.ASCII.GetString(bc7Dds.AsSpan(84, 4)));
        Assert.Equal(98u, BinaryPrimitives.ReadUInt32LittleEndian(bc7Dds.AsSpan(128, 4))); // BC7_UNORM
    }

    [Fact]
    public void LotusTextureReader_DecodesUncompressedBgraToRgba()
    {
        byte[] raw = BuildRawTextureHeader((uint)LotusTextureKind.Roughness, 0x0A, 1, 1, 2);
        var header = LotusTextureHeader.Parse(raw);
        Assert.Equal(LotusDdsFormat.Uncompressed, header.Format);
        Assert.False(header.UsesDx10);

        // 2x2 BGRA pixels: (B=10, G=20, R=30, A=255)
        byte[] bgra = [
            10, 20, 30, 255,  10, 20, 30, 255,
            10, 20, 30, 255,  10, 20, 30, 255,
        ];
        var img = LotusTextureReader.DecodeImage(header, bgra);
        Assert.Equal(2, img.Width);
        Assert.Equal(2, img.Height);
        Assert.Equal([30, 20, 10, 255], img.RgbaPixels[0..4]);
    }
}
