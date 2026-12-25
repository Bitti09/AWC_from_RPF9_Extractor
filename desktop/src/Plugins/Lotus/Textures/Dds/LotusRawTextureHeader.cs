using System.Buffers.Binary;
using System.Text;

namespace Awc.Plugin.Lotus.Textures.Dds;

public sealed record LotusRawTextureHeader(
    byte[] Hash,
    uint MergedFileCount,
    IReadOnlyList<string> FilePaths,
    string Arguments,
    uint FileType,
    byte Unknown1,
    byte FCacheImageCount,
    byte Unknown2,
    byte DdsFormatRaw,
    uint MipMapCount,
    IReadOnlyList<uint> FCacheImageOffsets,
    ushort WidthRatio,
    ushort HeightRatio,
    ushort BCacheMaxWidth,
    ushort BCacheMaxHeight,
    uint MaxSideLength,
    int HeaderEndOffset)
{
    public static LotusRawTextureHeader Parse(ReadOnlySpan<byte> data)
    {
        EnsureBounds(data, 0, 20);
        byte[] hash = data[0..16].ToArray();
        uint mergedCount = BinaryPrimitives.ReadUInt32LittleEndian(data[16..20]);

        int offset = 20;
        var paths = new List<string>((int)Math.Min(mergedCount, 256));
        for (uint i = 0; i < mergedCount; i++)
        {
            EnsureBounds(data, offset, 4);
            int pathLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            EnsureBounds(data, offset + 4, pathLen);
            paths.Add(Encoding.UTF8.GetString(data.Slice(offset + 4, pathLen)));
            offset += 4 + pathLen;
        }

        EnsureBounds(data, offset, 4);
        int argLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
        offset += 4;
        EnsureBounds(data, offset, argLen);
        string args = Encoding.UTF8.GetString(data.Slice(offset, argLen));
        offset += argLen;
        if (argLen > 0)
        {
            EnsureBounds(data, offset, 1);
            offset += 1;
        }

        EnsureBounds(data, offset, 12);
        uint fileType = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        byte unk1 = data[offset + 4];
        byte fCount = data[offset + 5];
        byte unk2 = data[offset + 6];
        byte ddsFmt = data[offset + 7];
        uint mipCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 8, 4));
        offset += 12;

        var fOffsets = new List<uint>((int)Math.Min(mipCount, 64));
        for (uint i = 0; i < mipCount; i++)
        {
            EnsureBounds(data, offset, 4);
            fOffsets.Add(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            offset += 4;
        }

        EnsureBounds(data, offset, 12);
        ushort widthRatio = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        ushort heightRatio = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 2, 2));
        ushort bMaxW = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 4, 2));
        ushort bMaxH = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 6, 2));
        uint maxSide = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 8, 4));
        offset += 12;

        return new LotusRawTextureHeader(
            hash, mergedCount, paths, args, fileType, unk1, fCount, unk2, ddsFmt,
            mipCount, fOffsets, widthRatio, heightRatio, bMaxW, bMaxH, maxSide, offset);
    }

    private static void EnsureBounds(ReadOnlySpan<byte> data, int offset, int len)
    {
        if (offset < 0 || len < 0 || offset + len > data.Length)
        {
            throw new InvalidDataException($"Lotus texture header truncated at offset {offset} (need {len}, have {data.Length}).");
        }
    }
}
