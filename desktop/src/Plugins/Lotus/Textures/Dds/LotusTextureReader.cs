using Awc.Core.Games;
using Awc.Plugin.Lotus.Compression;
using Awc.Plugin.Lotus.Package;
using Awc.Plugin.Lotus.Toc;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace Awc.Plugin.Lotus.Textures.Dds;

/// <summary>
/// Port of <c>lotus-utils-texture/src/utils.rs</c>. Builds DDS files from H/F/B cache trios
/// and decodes them into neutral <see cref="DecodedImage"/> instances via <c>BCnEncoder.Net</c>.
/// </summary>
public static class LotusTextureReader
{
    public static bool IsTexture(LotusPackage package, LotusTocNode node)
    {
        if (!node.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || package.H is null)
        {
            return false;
        }

        var hNode = package.H.GetFileNode(node.FullPath);
        if (hNode is null) return false;

        try
        {
            byte[] headerBytes = package.H.DecompressData(hNode);
            var raw = LotusRawTextureHeader.Parse(headerBytes);
            return LotusTextureKindExtensions.IsSupported(raw.FileType);
        }
        catch
        {
            return false;
        }
    }

    public static (byte[] DdsBytes, string FileName) ExtractDds(LotusPackage package, LotusTocNode node)
    {
        var hCache = package.H ?? throw new InvalidOperationException("No H cache found.");
        var hNode = hCache.GetFileNode(node.FullPath)
                    ?? throw new FileNotFoundException($"Header node not found: {node.FullPath}");
        byte[] headerBytes = hCache.DecompressData(hNode);
        var header = LotusTextureHeader.Parse(headerBytes);

        byte[] payload = ReadTexturePayload(package, node, header);
        byte[] ddsHeader = header.ToDdsHeaderBytes();
        var dds = new byte[ddsHeader.Length + payload.Length];
        ddsHeader.CopyTo(dds, 0);
        payload.CopyTo(dds, ddsHeader.Length);

        string stem = Path.GetFileNameWithoutExtension(node.Name);
        return (dds, stem + ".dds");
    }

    public static DecodedImage DecodeImage(LotusTextureHeader header, ReadOnlySpan<byte> payload)
    {
        int w = checked((int)header.Width);
        int h = checked((int)header.Height);

        if (header.Format == LotusDdsFormat.Uncompressed)
        {
            int expected = w * h * 4;
            if (payload.Length < expected)
            {
                throw new InvalidDataException($"Uncompressed texture payload truncated (have {payload.Length}, need {expected}).");
            }

            // BGRA -> RGBA
            var rgba = new byte[expected];
            for (int i = 0; i < expected; i += 4)
            {
                rgba[i] = payload[i + 2];
                rgba[i + 1] = payload[i + 1];
                rgba[i + 2] = payload[i];
                rgba[i + 3] = payload[i + 3];
            }
            return new DecodedImage(w, h, rgba);
        }

        CompressionFormat fmt = header.Format.ToBcnFormat()
                                ?? throw new NotSupportedException($"BCnEncoder decode not supported for {header.Format}.");

        var decoder = new BcDecoder();
        ColorRgba32[] pixels = decoder.DecodeRaw(payload.ToArray(), w, h, fmt);
        var outRgba = new byte[pixels.Length * 4];
        for (int i = 0; i < pixels.Length; i++)
        {
            outRgba[i * 4] = pixels[i].r;
            outRgba[i * 4 + 1] = pixels[i].g;
            outRgba[i * 4 + 2] = pixels[i].b;
            outRgba[i * 4 + 3] = pixels[i].a;
        }

        return new DecodedImage(w, h, outRgba);
    }

    private static byte[] ReadTexturePayload(LotusPackage package, LotusTocNode node, LotusTextureHeader header)
    {
        if (header.Raw.FCacheImageCount > 0)
        {
            var fCache = package.F ?? throw new InvalidOperationException("No F cache found.");
            var fNode = fCache.GetFileNode(node.FullPath)
                        ?? throw new FileNotFoundException($"F cache node not found: {node.FullPath}");

            if (fCache.IsPostEnsmallening && header.Raw.FCacheImageOffsets.Count > 0)
            {
                uint subOffset = header.Raw.FCacheImageOffsets[^1];
                using var handle = File.OpenHandle(fCache.CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                long realSubOffset = FindNearestBlockOffset(handle, fNode.CacheOffset, subOffset);
                return PostEnsmalleningDecompressor.Decompress(
                    handle,
                    fCache.CacheSize,
                    fNode.CacheOffset + realSubOffset,
                    fNode.CompressedLength,
                    header.DataSize);
            }

            byte[] fData = fCache.DecompressData(fNode);
            return SliceTail(fData, header.DataSize);
        }

        var bCache = package.B ?? throw new InvalidOperationException("No B cache found.");
        var bNode = bCache.GetFileNode(node.FullPath)
                    ?? throw new FileNotFoundException($"B cache node not found: {node.FullPath}");
        byte[] bData = bCache.DecompressData(bNode);
        return SliceTail(bData, header.DataSize);
    }

    private static long FindNearestBlockOffset(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        long baseOffset,
        uint targetSubOffset)
    {
        Span<byte> hdr = stackalloc byte[8];
        long top = 0;
        long bottom = 0;

        while (true)
        {
            int read = RandomAccess.Read(handle, hdr, baseOffset + top);
            if (read != 8 || !PostEnsmalleningDecompressor.TryParseBlockLengths(hdr, out int blockComp, out _))
            {
                break;
            }

            bottom = top;
            top += blockComp + 8;
            if (top >= targetSubOffset) break;
        }

        long diffTop = Math.Abs(top - targetSubOffset);
        long diffBottom = Math.Abs(targetSubOffset - bottom);
        return diffTop > diffBottom ? bottom : top;
    }

    private static byte[] SliceTail(byte[] data, int size)
    {
        if (data.Length < size)
        {
            throw new InvalidDataException($"Texture payload incomplete (have {data.Length}, need {size}).");
        }
        return data[(data.Length - size)..];
    }
}
