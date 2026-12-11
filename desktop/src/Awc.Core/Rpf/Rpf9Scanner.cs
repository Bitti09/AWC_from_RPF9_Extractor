using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Awc.Core.Containers;

namespace Awc.Core.Rpf;

public sealed class RpfError(string message) : Exception(message);

public sealed class RpfArchiveInfo
{
    public long Offset { get; set; }
    public uint DataOffset { get; set; }
    public uint Declared { get; set; }
    public int Found { get; set; }
}

public sealed class RpfEntry
{
    public string Kind { get; set; } = string.Empty; // "rpf", "awc", "zlib", "bk2"
    [JsonIgnore] public string DetectedType => Rpf9Scanner.FileType(this);
    public long Offset { get; set; }
    public long Stored { get; set; }
    public long Size { get; set; }
    public int ArchiveIndex { get; set; }
    public int Parts { get; set; } = 1;
    public byte[] Head { get; set; } = [];
}

public sealed class RpfIndex
{
    public string Path { get; }
    public long Size { get; }
    public List<RpfArchiveInfo> Archives { get; }
    public List<RpfEntry> Entries { get; }

    public RpfIndex(string path, long size, List<RpfArchiveInfo> archives, List<RpfEntry> entries)
    {
        Path = path;
        Size = size;
        Archives = archives;
        Entries = entries;
    }
}

/// <summary>
/// Scans unencrypted members of an RPF9 archive (zlib, ADAT/AWC, KB2x Bink 2, nested 9FPR).
/// Nothing is decrypted; reads/writes the v1 .rpf.json.gz cache compatible with Python awc_rpf.py.
/// </summary>
public static class Rpf9Scanner
{
    private const int HeaderLen = 64;
    private const long Align = 16;
    private const int ZlibChunk = 0x10000;
    private const int MaxAwcHeader = 8 << 20;
    private const int MaxUnpacked = 256 << 20;
    private const int WindowMin = 64 << 10;
    private const int WindowMax = 4 << 20;
    private const int CacheVersion = 1;

    private static readonly string[] KnownTags = ["PSIN", "PAMH", "MHIU", "RBF0", "SPS1", "RSC8", "0DRP"];

    private sealed class RpfCacheDoc
    {
        [JsonPropertyName("v")] public int Version { get; set; }
        [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("mtime")] public long Mtime { get; set; }
        [JsonPropertyName("archives")] public List<long[]> Archives { get; set; } = [];
        [JsonPropertyName("entries")] public List<JsonElement[]> Entries { get; set; } = [];
    }

    private static long AlignUp(long pos) => (pos + Align - 1) & ~(Align - 1);

    private static bool IsZlibSecondByte(byte b) => b is 0x01 or 0x5E or 0x9C or 0xDA;

    public static (uint DataOffset, uint Declared)? ParseHeader(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < HeaderLen || !raw[..4].SequenceEqual("9FPR"u8))
        {
            return null;
        }

        uint dataOff = BinaryPrimitives.ReadUInt32LittleEndian(raw[4..8]);
        if (dataOff < HeaderLen)
        {
            return null;
        }

        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(raw[0x24..0x28]);
        return (dataOff, declared);
    }

    public static long? GetAwcLength(Stream f, long pos, long end)
    {
        f.Seek(pos, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[16];
        if (AwcFile.ReadExact(f, hdr) < 16 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            return null;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..6]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..8]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        uint info = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);
        if (version != 1 || count is < 1 or > 65536 || info < 16 || info > (uint)Math.Min(MaxAwcHeader, end - pos))
        {
            return null;
        }

        var head = new byte[info];
        hdr.CopyTo(head);
        if (AwcFile.ReadExact(f, head.AsSpan(16)) < (int)info - 16)
        {
            return null;
        }

        int at = 16;
        if ((flags & 0x01) != 0) at += 2 * (int)count;
        if ((flags & 0x20) != 0) at += 4 * ((int)count + 1);
        if ((flags & 0x40) != 0) at += 4;
        int table = at + 4 * (int)count;
        if (table > head.Length)
        {
            return null;
        }

        long chunks = 0;
        for (int i = 0; i < count; i++)
        {
            chunks += BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(at + 4 * i, 4)) >> 29;
        }

        if (table + 8 * chunks > head.Length)
        {
            return null;
        }

        long length = info;
        for (long i = 0; i < chunks; i++)
        {
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(table + (int)(8 * i), 8));
            long chunkEnd = (long)(v & 0x0FFFFFFF) + (long)((v >> 28) & 0x0FFFFFFF);
            if (chunkEnd > length)
            {
                length = chunkEnd;
            }
        }

        return length <= end - pos ? length : null;
    }

    private static long? ParseBinkLength(ReadOnlySpan<byte> raw, long room)
    {
        if (raw.Length < 28 || !raw[..3].SequenceEqual("KB2"u8) || raw[3] is < (byte)'a' or > (byte)'z')
        {
            return null;
        }

        long length = BinaryPrimitives.ReadUInt32LittleEndian(raw[4..8]) + 8L;
        uint frames = BinaryPrimitives.ReadUInt32LittleEndian(raw[8..12]);
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(raw[20..24]);
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(raw[24..28]);
        bool plausible = frames is >= 1 and <= 10_000_000 && width is >= 1 and <= 16384 && height is >= 1 and <= 16384;
        return plausible && length >= 28 && length <= room ? length : null;
    }

    private static (long Stored, long Size, byte[] Head)? InflateAt(Stream f, long pos, long end, Action<ReadOnlySpan<byte>>? sink = null)
    {
        long maxAvail = end - pos;
        if (maxAvail < 6)
        {
            return null;
        }

        f.Seek(pos, SeekOrigin.Begin);
        using var slice = new BoundedReadStream(f, pos, maxAvail);
        try
        {
            using var z = new ZLibStream(slice, CompressionMode.Decompress, leaveOpen: true);
            var outBuf = new byte[65536];
            var head = new byte[16];
            int headLen = 0;
            long totalOut = 0;
            uint adler = 1;

            while (true)
            {
                int n = z.Read(outBuf, 0, outBuf.Length);
                if (n == 0)
                {
                    break;
                }

                totalOut += n;
                if (totalOut > MaxUnpacked)
                {
                    return null;
                }

                adler = ZlibHelper.ComputeAdler32(outBuf.AsSpan(0, n), adler);

                if (headLen < 16)
                {
                    int take = Math.Min(16 - headLen, n);
                    Array.Copy(outBuf, 0, head, headLen, take);
                    headLen += take;
                }

                sink?.Invoke(outBuf.AsSpan(0, n));
            }

            if (totalOut == 0)
            {
                return null;
            }

            long reported = slice.BytesConsumed;
            int tailLen = (int)Math.Min(reported, 32768);
            long tailStart = pos + reported - tailLen;
            var tailBuf = new byte[tailLen];
            f.Seek(tailStart, SeekOrigin.Begin);
            int tailGot = AwcFile.ReadExact(f, tailBuf);
            int exactRel = ZlibHelper.FindAdlerTrailer(tailBuf.AsSpan(0, tailGot), 0, tailGot, adler);
            long stored = (tailStart - pos) + exactRel;
            return (stored, totalOut, head[..headLen]);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public static RpfIndex Scan(string path, Action<double>? progress = null, CancellationToken cancellationToken = default)
    {
        long end = new FileInfo(path).Length;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        Span<byte> rootHdr = stackalloc byte[HeaderLen];
        if (AwcFile.ReadExact(f, rootHdr) < HeaderLen)
        {
            throw new RpfError($"Not an RPF9 archive: {path}");
        }

        var rootInfo = ParseHeader(rootHdr);
        if (!rootInfo.HasValue || rootInfo.Value.DataOffset > end)
        {
            throw new RpfError($"Not an RPF9 archive: {path}");
        }

        var archives = new List<RpfArchiveInfo>
        {
            new() { Offset = 0, DataOffset = rootInfo.Value.DataOffset, Declared = rootInfo.Value.Declared },
        };
        var entries = new List<RpfEntry>();
        var index = new RpfIndex(path, end, archives, entries);

        long pos = AlignUp(rootInfo.Value.DataOffset);
        long windowBase = 0;
        int windowLen = 0;
        int windowSize = WindowMin;
        var buf = new byte[WindowMax];
        long lastZlibSize = 0;
        Span<byte> memberHdr = stackalloc byte[HeaderLen];

        while (pos < end)
        {
            if (pos < windowBase || pos >= windowBase + windowLen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                windowSize = pos == windowBase + windowLen ? Math.Min(windowSize * 2, WindowMax) : WindowMin;
                f.Seek(pos, SeekOrigin.Begin);
                windowBase = pos;
                windowLen = AwcFile.ReadExact(f, buf.AsSpan(0, (int)Math.Min(windowSize, end - pos)));
                if (windowLen <= 0)
                {
                    break;
                }
                progress?.Invoke(pos / (double)end);
            }

            int rel = (int)(pos - windowBase);
            byte b0 = buf[rel];
            bool plausible = b0 switch
            {
                0x78 => rel + 1 < windowLen && IsZlibSecondByte(buf[rel + 1]),
                0x39 => rel + 4 <= windowLen && buf.AsSpan(rel, 4).SequenceEqual("9FPR"u8),
                0x41 => rel + 4 <= windowLen && buf.AsSpan(rel, 4).SequenceEqual("ADAT"u8),
                0x4B => rel + 3 <= windowLen && buf.AsSpan(rel, 3).SequenceEqual("KB2"u8),
                _ => false,
            };

            if (!plausible)
            {
                pos += Align;
                continue;
            }

            probe.Seek(pos, SeekOrigin.Begin);
            int gotHdr = AwcFile.ReadExact(probe, memberHdr);
            (string Kind, long Stored, long Size, byte[] Head, (uint DataOff, uint Decl)? Nested)? hit = null;

            if (gotHdr >= 2 && memberHdr[0] == 0x78 && IsZlibSecondByte(memberHdr[1]))
            {
                var z = InflateAt(probe, pos, end);
                if (z.HasValue)
                {
                    hit = ("zlib", z.Value.Stored, z.Value.Size, z.Value.Head, null);
                }
            }
            else if (gotHdr >= HeaderLen && memberHdr[..4].SequenceEqual("9FPR"u8))
            {
                var nested = ParseHeader(memberHdr);
                if (nested.HasValue && nested.Value.DataOffset <= end - pos)
                {
                    hit = ("rpf", nested.Value.DataOffset, nested.Value.DataOffset, memberHdr[..16].ToArray(), nested);
                }
            }
            else if (gotHdr >= 16 && memberHdr[..4].SequenceEqual("ADAT"u8))
            {
                var len = GetAwcLength(probe, pos, end);
                if (len.HasValue)
                {
                    hit = ("awc", len.Value, len.Value, memberHdr[..16].ToArray(), null);
                }
            }
            else if (gotHdr >= 28 && memberHdr[..3].SequenceEqual("KB2"u8))
            {
                var len = ParseBinkLength(memberHdr, end - pos);
                if (len.HasValue)
                {
                    hit = ("bk2", len.Value, len.Value, memberHdr[..16].ToArray(), null);
                }
            }

            if (!hit.HasValue)
            {
                pos += Align;
                continue;
            }

            var (kind, stored, size, head, nestedHdr) = hit.Value;
            var prev = entries.Count > 0 ? entries[^1] : null;
            if (kind == "zlib" && prev is { Kind: "zlib" } && lastZlibSize == ZlibChunk && pos == AlignUp(prev.Offset + prev.Stored))
            {
                prev.Stored = pos + stored - prev.Offset;
                prev.Size += size;
                prev.Parts++;
            }
            else
            {
                if (kind == "rpf" && nestedHdr.HasValue)
                {
                    archives[0].Found++;
                    archives.Add(new RpfArchiveInfo
                    {
                        Offset = pos,
                        DataOffset = nestedHdr.Value.DataOff,
                        Declared = nestedHdr.Value.Decl,
                    });
                }
                else
                {
                    archives[^1].Found++;
                }

                entries.Add(new RpfEntry
                {
                    Kind = kind,
                    Offset = pos,
                    Stored = stored,
                    Size = size,
                    ArchiveIndex = archives.Count - 1,
                    Parts = 1,
                    Head = head,
                });
            }

            lastZlibSize = kind == "zlib" ? size : 0;
            pos = AlignUp(pos + stored);
        }

        progress?.Invoke(1.0);
        return index;
    }

    public static string FileType(RpfEntry entry)
    {
        if (entry.Kind != "zlib")
        {
            return entry.Kind;
        }

        var head = entry.Head.AsSpan();
        if (head.StartsWith("ADAT"u8)) return "awc";
        if (head.StartsWith("KB2"u8)) return "bk2";
        if (head.StartsWith("9FPR"u8)) return "rpf";

        var text = head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? head[3..] : head;
        if (!text.IsEmpty && IsAllPrintable(text))
        {
            bool markup = text.StartsWith("<?xml"u8) || (text.Length >= 2 && text[0] == (byte)'<' && char.IsAsciiLetter((char)text[1]));
            return markup ? "xml" : "txt";
        }

        if (head.Length >= 4)
        {
            string tag = Encoding.ASCII.GetString(head[..4]);
            if (KnownTags.Contains(tag, StringComparer.Ordinal))
            {
                return tag.ToLowerInvariant();
            }
        }

        return "bin";
    }

    public static string MemberName(RpfIndex index, RpfEntry entry)
    {
        string kind = FileType(entry);
        string rel = $"{kind}/{entry.Offset:x12}.{kind}";
        return entry.ArchiveIndex > 0
            ? $"rpf_{index.Archives[entry.ArchiveIndex].Offset:x12}/{rel}"
            : rel;
    }

    public static byte[] ReadMember(string archivePath, RpfEntry entry, CancellationToken cancellationToken = default)
    {
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var ms = new MemoryStream((int)Math.Min(entry.Size, int.MaxValue));
        CopyMember(fs, entry, ms.Write, cancellationToken);
        return ms.ToArray();
    }

    public static void ExtractMember(string archivePath, RpfEntry entry, string targetPath, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetPath))!);
        string part = targetPath + ".part";
        try
        {
            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var outFs = File.Create(part))
            {
                CopyMember(fs, entry, outFs.Write, cancellationToken);
            }
            File.Move(part, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(part))
            {
                try { File.Delete(part); } catch { /* ignore */ }
            }
        }
    }

    public static string GetCacheFilePath(string archivePath)
    {
        string dir = Awc.Core.Storage.AppPaths.Default.RpfCacheDir;
        Directory.CreateDirectory(dir);
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(archivePath).ToLowerInvariant()));
        return Path.Combine(dir, Convert.ToHexStringLower(hash) + ".rpf.json.gz");
    }

    public static (RpfIndex Index, bool FromCache) CachedScan(
        string path,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default,
        bool useCache = true)
    {
        if (useCache)
        {
            var loaded = LoadIndex(path);
            if (loaded is not null)
            {
                return (loaded, true);
            }
        }

        var fi = new FileInfo(path);
        long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
        var index = Scan(path, progress, cancellationToken);
        SaveIndex(index, mtime);
        return (index, false);
    }

    public static RpfIndex? LoadIndex(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            long size = fi.Length;
            long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
            string cf = GetCacheFilePath(path);
            if (!File.Exists(cf))
            {
                return null;
            }

            using var fs = File.OpenRead(cf);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            var doc = JsonSerializer.Deserialize<RpfCacheDoc>(gz);
            if (doc is null || doc.Version != CacheVersion || doc.Size != size || doc.Mtime != mtime)
            {
                return null;
            }

            var archives = doc.Archives.Select(a => new RpfArchiveInfo
            {
                Offset = a[0],
                DataOffset = (uint)a[1],
                Declared = (uint)a[2],
                Found = (int)a[3],
            }).ToList();

            var entries = doc.Entries.Select(e => new RpfEntry
            {
                Kind = e[0].GetString() ?? "bin",
                Offset = e[1].GetInt64(),
                Stored = e[2].GetInt64(),
                Size = e[3].GetInt64(),
                ArchiveIndex = e[4].GetInt32(),
                Parts = e[5].GetInt32(),
                Head = Convert.FromHexString(e[6].GetString() ?? string.Empty),
            }).ToList();

            return new RpfIndex(path, size, archives, entries);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveIndex(RpfIndex index, long mtime)
    {
        string target = GetCacheFilePath(index.Path);
        string part = target + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var doc = new RpfCacheDoc
            {
                Version = CacheVersion,
                Path = index.Path,
                Size = index.Size,
                Mtime = mtime,
                Archives = index.Archives.Select(a => new long[] { a.Offset, a.DataOffset, a.Declared, a.Found }).ToList(),
                Entries = index.Entries.Select(e => new[]
                {
                    JsonSerializer.SerializeToElement(e.Kind),
                    JsonSerializer.SerializeToElement(e.Offset),
                    JsonSerializer.SerializeToElement(e.Stored),
                    JsonSerializer.SerializeToElement(e.Size),
                    JsonSerializer.SerializeToElement(e.ArchiveIndex),
                    JsonSerializer.SerializeToElement(e.Parts),
                    JsonSerializer.SerializeToElement(Convert.ToHexStringLower(e.Head)),
                }).ToList(),
            };

            using (var fs = File.Create(part))
            using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            {
                JsonSerializer.Serialize(gz, doc);
            }

            File.Move(part, target, overwrite: true);
        }
        catch
        {
            if (File.Exists(part))
            {
                try { File.Delete(part); } catch { /* ignore */ }
            }
        }
    }

    private static void CopyMember(Stream f, RpfEntry entry, Action<ReadOnlySpan<byte>> sink, CancellationToken cancellationToken)
    {
        long done = 0;
        void Put(ReadOnlySpan<byte> data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            done += data.Length;
            sink(data);
        }

        if (entry.Kind != "zlib")
        {
            f.Seek(entry.Offset, SeekOrigin.Begin);
            long left = entry.Stored;
            var buf = new byte[1 << 20];
            while (left > 0)
            {
                int n = f.Read(buf, 0, (int)Math.Min(left, buf.Length));
                if (n == 0) break;
                left -= n;
                Put(buf.AsSpan(0, n));
            }
        }
        else
        {
            long pos = entry.Offset;
            long end = entry.Offset + entry.Stored;
            for (int i = 0; i < entry.Parts; i++)
            {
                var got = InflateAt(f, pos, end, Put);
                if (!got.HasValue)
                {
                    throw new RpfError($"Broken zlib stream at {pos}");
                }
                pos = AlignUp(pos + got.Value.Stored);
            }
        }

        if (done != entry.Size)
        {
            throw new RpfError($"Member at {entry.Offset} changed since scan (expected {entry.Size}, got {done}).");
        }
    }

    private static bool IsAllPrintable(ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            if (b is not ((>= 0x20 and < 0x7F) or 9 or 10 or 13))
            {
                return false;
            }
        }
        return true;
    }

    private sealed class BoundedReadStream(Stream inner, long start, long maxLength) : Stream
    {
        private long _consumed;
        public long BytesConsumed => _consumed;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => maxLength;
        public override long Position { get => _consumed; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long rem = maxLength - _consumed;
            if (rem <= 0) return 0;
            if (inner.Position != start + _consumed)
            {
                inner.Seek(start + _consumed, SeekOrigin.Begin);
            }
            int n = inner.Read(buffer, offset, (int)Math.Min(count, rem));
            _consumed += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
