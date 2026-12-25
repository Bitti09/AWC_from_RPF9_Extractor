using Awc.Plugin.Lotus.Compression;
using Awc.Plugin.Lotus.Toc;
using Microsoft.Win32.SafeHandles;

namespace Awc.Plugin.Lotus;

/// <summary>
/// Thread-safe reader for a Warframe/Soulframe <c>.toc</c> / <c>.cache</c> pair using
/// <see cref="RandomAccess"/> (zero seek locks or thread-local file maps).
/// </summary>
public sealed class CachePairReader : IDisposable
{
    private readonly LotusToc _toc;
    private SafeFileHandle? _cacheHandle;

    public string TocPath { get; }
    public string CachePath { get; }
    public long CacheSize { get; }
    public bool IsPostEnsmallening { get; private set; }

    public IReadOnlyList<LotusTocNode> Directories => _toc.Directories;
    public IReadOnlyList<LotusTocNode> Files => _toc.Files;

    public CachePairReader(string tocPath, string cachePath, bool isPostEnsmallening = true)
    {
        TocPath = tocPath;
        CachePath = cachePath;
        IsPostEnsmallening = isPostEnsmallening;
        _toc = new LotusToc(tocPath);
        CacheSize = File.Exists(cachePath) ? new FileInfo(cachePath).Length : 0;
    }

    public void ReadToc(bool includeDeleted = false)
    {
        _toc.Read(includeDeleted);

        // Auto-detect post-ensmallening layout from the first compressed entry.
        var firstCompressed = _toc.Files.FirstOrDefault(n => n.CompressedLength != n.Length && n.CacheOffset >= 0);
        if (firstCompressed is not null && File.Exists(CachePath))
        {
            var handle = EnsureHandle();
            Span<byte> header = stackalloc byte[8];
            if (RandomAccess.Read(handle, header, firstCompressed.CacheOffset) == 8)
            {
                IsPostEnsmallening = PostEnsmalleningDecompressor.IsPostEnsmalleningHeader(header);
            }
        }
    }

    public LotusTocNode? GetDirectoryNode(string path) => _toc.GetDirectoryNode(path);
    public LotusTocNode? GetFileNode(string path) => _toc.GetFileNode(path);

    public bool RequiresOodle(LotusTocNode fileNode)
    {
        if (!IsPostEnsmallening || fileNode.CompressedLength == fileNode.Length || OodleNative.IsAvailable)
        {
            return false;
        }

        if (!File.Exists(CachePath) || fileNode.CacheOffset < 0)
        {
            return false;
        }

        var handle = EnsureHandle();
        Span<byte> peek = stackalloc byte[9];
        int read = RandomAccess.Read(handle, peek, fileNode.CacheOffset);
        if (read >= 9 && PostEnsmalleningDecompressor.IsPostEnsmalleningHeader(peek[..8]))
        {
            return peek[8] == 0x8C;
        }

        return read >= 1 && peek[0] == 0x8C;
    }

    public byte[] GetRawData(LotusTocNode fileNode)
    {
        var handle = EnsureHandle();
        var data = new byte[fileNode.CompressedLength];
        int read = RandomAccess.Read(handle, data, fileNode.CacheOffset);
        if (read != data.Length)
        {
            throw new EndOfStreamException($"Expected {data.Length} bytes at 0x{fileNode.CacheOffset:X}, read {read}.");
        }
        return data;
    }

    public byte[] DecompressData(LotusTocNode fileNode)
    {
        if (fileNode.CompressedLength == fileNode.Length)
        {
            return GetRawData(fileNode);
        }

        var handle = EnsureHandle();
        if (IsPostEnsmallening)
        {
            return PostEnsmalleningDecompressor.Decompress(
                handle,
                CacheSize,
                fileNode.CacheOffset,
                fileNode.CompressedLength,
                fileNode.Length);
        }

        byte[] raw = GetRawData(fileNode);
        return PreEnsmalleningDecompressor.Decompress(raw, fileNode.Length);
    }

    private SafeFileHandle EnsureHandle()
    {
        if (_cacheHandle is null || _cacheHandle.IsClosed)
        {
            _cacheHandle = File.OpenHandle(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        return _cacheHandle;
    }

    public void Dispose()
    {
        _toc.Clear();
        _cacheHandle?.Dispose();
        _cacheHandle = null;
    }
}
