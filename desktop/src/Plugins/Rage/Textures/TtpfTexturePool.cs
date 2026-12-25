using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace Awc.Plugin.Rage.Textures;

public sealed class LogoError(string message) : Exception(message);

public sealed record DecodedLogo(int Width, int Height, byte[] RgbaPixels);

/// <summary>
/// Reads radio station logos from the game's UI texture pool (ttdb_ui.ttpf).
/// Handles single-level 2D BC1/BC7 textures stored in plain or zlib chunks with AMD GFX10 4 KiB standard swizzle.
/// </summary>
public sealed class TtpfTexturePool : IDisposable
{
    private const int TileSize = 4096;
    private const uint EtpfVersion = 634;
    private const int MaxSide = 1024;

    private readonly record struct ChunkInfo(long VirtualAddress, long Size, long FileOffset, long StoredSize, int Codec);

    private static readonly Dictionary<int, int> BlockBytes = new()
    {
        [71] = 8,   // BC1
        [72] = 8,   // BC1 sRGB
        [98] = 16,  // BC7
        [99] = 16,  // BC7 sRGB
    };

    private static readonly (char Axis, int Bit)[] Swizzle8 =
    [
        ('x', 0), ('y', 0), ('y', 1), ('x', 1), ('x', 2), ('y', 2), ('x', 3), ('y', 3), ('x', 4),
    ];

    private static readonly (char Axis, int Bit)[] Swizzle16 =
    [
        ('y', 0), ('y', 1), ('x', 0), ('x', 1), ('y', 2), ('x', 2), ('y', 3), ('x', 3),
    ];

    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long _fileLength;
    private readonly List<ChunkInfo> _chunks = [];
    private readonly Dictionary<ulong, long> _index = [];
    private readonly Dictionary<(long Offset, long Stored, long Length, int Codec), byte[]> _chunkCache = [];
    private readonly Queue<(long Offset, long Stored, long Length, int Codec)> _cacheOrder = [];
    private readonly BcDecoder _bcDecoder = new();

    public TtpfTexturePool(string path)
    {
        _fileLength = new FileInfo(path).Length;
        _mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _mmf.CreateViewAccessor(0, _fileLength, MemoryMappedFileAccess.Read);
        try
        {
            ReadTables();
        }
        catch (Exception ex) when (ex is not LogoError)
        {
            Dispose();
            throw new LogoError($"Not a texture pool this reader understands: {ex.Message}");
        }
    }

    public bool ContainsKey(ulong assetKey) => _index.ContainsKey(assetKey);

    public DecodedLogo? DecodeLogo(ulong assetKey)
    {
        if (!_index.TryGetValue(assetKey, out long at))
        {
            return null;
        }

        Span<byte> desc = stackalloc byte[16];
        ReadBytes(at, desc);
        uint a = BinaryPrimitives.ReadUInt32LittleEndian(desc[0..4]);
        uint b = BinaryPrimitives.ReadUInt32LittleEndian(desc[4..8]);
        uint c = BinaryPrimitives.ReadUInt32LittleEndian(desc[8..12]);

        int width = (int)(a & 0x3FFF) + 1;
        int height = (int)((a >> 14) & 0x3FFF) + 1;
        int fmt = (int)((b >> 3) & 0x7F);
        int mips = (int)((a >> 28) + (b & 7));

        if (!BlockBytes.TryGetValue(fmt, out int blockSize)
            || mips != 1
            || width is < 64 or > MaxSide
            || height is < 64 or > MaxSide
            || (width & 3) != 0
            || (height & 3) != 0)
        {
            throw new LogoError($"Not a logo texture (format {fmt}, {width}x{height}, {mips} levels).");
        }

        int across = width / 4;
        int down = height / 4;
        var order = blockSize == 8 ? Swizzle8 : Swizzle16;
        int tileW = 1 << order.Count(o => o.Axis == 'x');
        int tileH = 1 << order.Count(o => o.Axis == 'y');
        int columns = (across + tileW - 1) / tileW;
        int rows = (down + tileH - 1) / tileH;

        long virtualAddr = (long)(c & 0x1FFFFF) * TileSize;
        byte[] tiled = ReadVirtual(virtualAddr, columns * rows * TileSize);
        byte[] linear = Untile(tiled, across, down, blockSize, order, tileW, tileH, columns);

        CompressionFormat compression = fmt is 71 or 72 ? CompressionFormat.Bc1WithAlpha : CompressionFormat.Bc7;
        ColorRgba32[] pixels = _bcDecoder.DecodeRaw(linear, width, height, compression);
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i++)
        {
            int dst = i * 4;
            rgba[dst] = pixels[i].r;
            rgba[dst + 1] = pixels[i].g;
            rgba[dst + 2] = pixels[i].b;
            rgba[dst + 3] = pixels[i].a;
        }

        return new DecodedLogo(width, height, rgba);
    }

    private void ReadTables()
    {
        if (_fileLength < 24)
        {
            throw new LogoError("File too small.");
        }

        Span<byte> hdr = stackalloc byte[24];
        ReadBytes(0, hdr);
        if (!hdr[..4].SequenceEqual("RDS5"u8))
        {
            throw new LogoError("Missing RDS5 header.");
        }

        uint n = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
        if (n is < 3 or > 1_000_002 || 24L + (n - 1L) * 8L > _fileLength)
        {
            throw new LogoError("Invalid RDS5 chunk table.");
        }

        int entryCount = (int)(n - 1);
        var tableBytes = new byte[entryCount * 8];
        ReadBytes(24, tableBytes);

        var table = new ulong[entryCount];
        for (int i = 0; i < entryCount; i++)
        {
            table[i] = BinaryPrimitives.ReadUInt64LittleEndian(tableBytes.AsSpan(i * 8, 8));
        }

        for (int i = 0; i < entryCount - 1; i++)
        {
            ulong here = table[i];
            ulong next = table[i + 1];
            long offset = (long)(here & 0x3FFFFFF) * 256L;
            long end = (long)(next & 0x3FFFFFF) * 256L;
            long address = (long)((here >> 30) & 0x3FFFFF) * 4096L;
            long stop = (long)((next >> 30) & 0x3FFFFF) * 4096L;
            long padding = (long)(here >> 52);
            int codec = (int)((here >> 26) & 15);
            _chunks.Add(new ChunkInfo(address, stop - address, offset, end - offset - padding, codec));
        }

        long head = (24L + (n - 1L) * 8L + 255L) & ~255L;
        if (head + 16 > _fileLength)
        {
            throw new LogoError("Missing ETPF header.");
        }

        Span<byte> etpf = stackalloc byte[16];
        ReadBytes(head, etpf);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(etpf[4..8]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(etpf[8..12]);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(etpf[12..16]);

        if (!etpf[..4].SequenceEqual("ETPF"u8)
            || version != EtpfVersion
            || count is < 1 or > 250_000
            || size < count * 24UL
            || head + 16 + size > _fileLength)
        {
            throw new LogoError("Invalid ETPF texture records.");
        }

        long records = head + 16;
        var keyBytes = new byte[count * 8];
        ReadBytes(records + count * 16L, keyBytes);
        for (int i = 0; i < count; i++)
        {
            ulong key = BinaryPrimitives.ReadUInt64LittleEndian(keyBytes.AsSpan(i * 8, 8));
            _index[key] = records + 16L * i;
        }
    }

    private byte[] GetChunkBytes(ChunkInfo chunk)
    {
        var cacheKey = (chunk.FileOffset, chunk.StoredSize, chunk.Size, chunk.Codec);
        if (_chunkCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        if (chunk.StoredSize < 1 || chunk.FileOffset + chunk.StoredSize > _fileLength || chunk.Size > (64L << 20))
        {
            throw new LogoError("Chunk outside file bounds.");
        }

        var raw = new byte[chunk.StoredSize];
        ReadBytes(chunk.FileOffset, raw);

        byte[] result;
        if (chunk.Codec == 8)
        {
            result = new byte[chunk.Size];
            using var ms = new MemoryStream(raw);
            using var z = new ZLibStream(ms, CompressionMode.Decompress);
            int total = 0;
            while (total < result.Length)
            {
                int n = z.Read(result, total, result.Length - total);
                if (n == 0) break;
                total += n;
            }
            if (total != result.Length)
            {
                throw new LogoError("Decompressed chunk length mismatch.");
            }
        }
        else if (chunk.Codec == 0)
        {
            if (raw.Length != chunk.Size)
            {
                throw new LogoError("Plain chunk length mismatch.");
            }
            result = raw;
        }
        else
        {
            throw new LogoError($"Unsupported chunk compression codec {chunk.Codec}.");
        }

        if (_chunkCache.Count >= 16 && _cacheOrder.Count > 0)
        {
            _chunkCache.Remove(_cacheOrder.Dequeue());
        }
        _chunkCache[cacheKey] = result;
        _cacheOrder.Enqueue(cacheKey);
        return result;
    }

    private byte[] ReadVirtual(long address, int size)
    {
        var output = new byte[size];
        long done = 0;
        foreach (var chunk in _chunks)
        {
            if (chunk.VirtualAddress + chunk.Size <= address || chunk.VirtualAddress >= address + size)
            {
                continue;
            }

            byte[] raw = GetChunkBytes(chunk);
            long lo = Math.Max(address, chunk.VirtualAddress);
            long hi = Math.Min(address + size, chunk.VirtualAddress + chunk.Size);
            int len = (int)(hi - lo);
            Array.Copy(raw, (int)(lo - chunk.VirtualAddress), output, (int)(lo - address), len);
            done += len;
        }

        if (done != size)
        {
            throw new LogoError("Texture is not completely stored in virtual chunks.");
        }

        return output;
    }

    private static byte[] Untile(
        byte[] tiled,
        int across,
        int down,
        int blockSize,
        (char Axis, int Bit)[] order,
        int tileW,
        int tileH,
        int columns)
    {
        static int Spread(int value, char axis, (char Axis, int Bit)[] ord)
        {
            int acc = 0;
            for (int n = 0; n < ord.Length; n++)
            {
                if (ord[n].Axis == axis)
                {
                    acc |= ((value >> ord[n].Bit) & 1) << n;
                }
            }
            return acc;
        }

        var inX = new int[tileW];
        for (int x = 0; x < tileW; x++) inX[x] = Spread(x, 'x', order) * blockSize;

        var inY = new int[tileH];
        for (int y = 0; y < tileH; y++) inY[y] = Spread(y, 'y', order) * blockSize;

        var output = new byte[across * down * blockSize];
        for (int y = 0; y < down; y++)
        {
            int row = (y / tileH) * columns;
            int yMod = y % tileH;
            for (int x = 0; x < across; x++)
            {
                int src = (row + x / tileW) * TileSize + inX[x % tileW] + inY[yMod];
                int dst = (y * across + x) * blockSize;
                Buffer.BlockCopy(tiled, src, output, dst, blockSize);
            }
        }

        return output;
    }

    private void ReadBytes(long offset, Span<byte> destination)
    {
        if (destination.Length == 0) return;
        byte[] tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(destination.Length);
        try
        {
            _view.ReadArray(offset, tmp, 0, destination.Length);
            tmp.AsSpan(0, destination.Length).CopyTo(destination);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    public void Dispose()
    {
        _view.Dispose();
        _mmf.Dispose();
    }
}
