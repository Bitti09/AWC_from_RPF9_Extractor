using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Awc.Plugin.Rage.Containers;

namespace Awc.Plugin.Rage.Rpf;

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
    public string Kind { get; set; } = string.Empty; // "rpf", "awc", "zlib", "bk2", ...
    [JsonIgnore] public string DetectedType => Rpf9Scanner.FileType(this);
    public long Offset { get; set; }
    public long Stored { get; set; }
    public long Size { get; set; }
    public int ArchiveIndex { get; set; }
    public int Parts { get; set; } = 1;
    public byte[] Head { get; set; } = [];

    // Filled when the table of contents was decrypted; Slot < 0 for raw-scan entries.
    public int Slot { get; set; } = -1;
    public ulong PathHash { get; set; }
    public bool IsResource { get; set; }
    public bool IsEncrypted { get; set; }
    public bool HasChunks { get; set; }
    public byte ExtensionCode { get; set; }
    public int ResourceVersion { get; set; }
    public long SystemSize { get; set; }
    public long GraphicsSize { get; set; }
    public byte[]? EncDescriptor { get; set; }

    [JsonIgnore] public bool FromToc => Slot >= 0;
    [JsonIgnore] public string PathHashText => PathHash == 0 ? string.Empty : $"{PathHash:X16}";
    [JsonIgnore] public string TraitsText
    {
        get
        {
            if (IsResource && IsEncrypted) return "resource, encrypted";
            if (IsResource) return "resource";
            if (IsEncrypted) return "encrypted";
            return HasChunks ? "chunked" : string.Empty;
        }
    }
}

public sealed class RpfIndex
{
    public string Path { get; }
    public long Size { get; }
    public List<RpfArchiveInfo> Archives { get; }
    public List<RpfEntry> Entries { get; }
    public string Mode { get; set; } = "scan";
    public string? Platform { get; set; }
    public string? CipherStamp { get; set; }
    public string? FallbackReason { get; set; }

    public RpfIndex(string path, long size, List<RpfArchiveInfo> archives, List<RpfEntry> entries)
    {
        Path = path;
        Size = size;
        Archives = archives;
        Entries = entries;
    }
}

/// <summary>
/// Reads RPF9 archives. When the game executable can supply the cipher data the
/// table of contents is decrypted and parsed exactly; otherwise (or on any failure)
/// the clear-content scan remains as fallback. Reads/writes the v2 .rpf.json.gz cache.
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
    private const int CacheVersion = 2;
    private const int MaxNestedDepth = 8;
    private const int MaxNestedArchives = 4096;

    private static readonly string[] KnownTags = ["PSIN", "PAMH", "MHIU", "RBF0", "SPS1", "RSC8", "0DRP"];

    private sealed class RpfCacheDoc
    {
        [JsonPropertyName("v")] public int Version { get; set; }
        [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("mtime")] public long Mtime { get; set; }
        [JsonPropertyName("mode")] public string Mode { get; set; } = "scan";
        [JsonPropertyName("platform")] public string? Platform { get; set; }
        [JsonPropertyName("stamp")] public string? CipherStamp { get; set; }
        [JsonPropertyName("fallback")] public string? FallbackReason { get; set; }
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
        string? failure = null;
        if (Rpf9KeySource.TryGetCipher(path, out Rpf9KeySource.LoadedCipher? loaded, out string? keyError) &&
            loaded is not null)
        {
            try
            {
                var exact = ScanToc(path, loaded, progress, cancellationToken);
                if (exact.Entries.Count > 0 || (exact.Archives.Count > 0 && exact.Archives[0].Declared == 0))
                    return exact;
                failure = "The decrypted table of contents contained no members.";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
        }
        else
        {
            failure = keyError;
        }

        var raw = ScanRaw(path, progress, cancellationToken);
        raw.FallbackReason = failure;
        return raw;
    }

    private static RpfIndex ScanRaw(string path, Action<double>? progress, CancellationToken cancellationToken)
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

    private static RpfIndex ScanToc(string archivePath, Rpf9KeySource.LoadedCipher loaded,
        Action<double>? progress, CancellationToken cancellationToken)
    {
        using var f = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long fileLength = f.Length;
        var archives = new List<RpfArchiveInfo>();
        var entries = new List<RpfEntry>();
        var index = new RpfIndex(archivePath, fileLength, archives, entries)
        {
            Mode = "toc",
            Platform = loaded.Platform,
            CipherStamp = loaded.Stamp,
        };

        int archiveCount = 0;
        double reported = 0;
        void Report(double fraction)
        {
            if (fraction > reported)
            {
                reported = fraction;
                progress?.Invoke(Math.Min(1.0, fraction));
            }
        }

        void ReadArchive(long baseOffset, long archiveSize, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > MaxNestedDepth || archiveCount >= MaxNestedArchives)
                return;
            if (archiveSize < HeaderLen || baseOffset < 0 || baseOffset + HeaderLen > fileLength)
                throw new InvalidDataException("RPF9 archive header is out of range.");

            var header = new byte[HeaderLen];
            f.Seek(baseOffset, SeekOrigin.Begin);
            if (AwcFile.ReadExact(f, header) < HeaderLen || !header.AsSpan(0, 4).SequenceEqual("9FPR"u8))
                throw new InvalidDataException("Not an RPF9 archive header.");
            var parsed = ParseHeader(header);
            if (!parsed.HasValue || parsed.Value.DataOffset < HeaderLen || parsed.Value.DataOffset > archiveSize)
                throw new InvalidDataException("Invalid RPF9 table-of-contents size.");
            int tocLength = (int)parsed.Value.DataOffset - 0x40;
            if (tocLength <= 0 || tocLength % 16 != 0 || 0x40L + tocLength > archiveSize)
                throw new InvalidDataException("Invalid RPF9 table-of-contents size.");

            var toc = new byte[tocLength];
            f.Seek(baseOffset + 0x40, SeekOrigin.Begin);
            if (AwcFile.ReadExact(f, toc) < tocLength)
                throw new InvalidDataException("RPF9 table of contents is truncated.");
            loaded.Cipher.DecodeToc(header, toc);
            var members = Rpf9TocParser.Parse(toc, parsed.Value.DataOffset, archiveSize);

            int archiveIndex = archives.Count;
            archiveCount++;
            archives.Add(new RpfArchiveInfo
            {
                Offset = baseOffset,
                DataOffset = parsed.Value.DataOffset,
                Declared = parsed.Value.Declared,
                Found = members.Count,
            });

            foreach (var member in members)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long absolute = baseOffset + member.Offset;
                entries.Add(CreateTocEntry(f, loaded.Cipher, member, absolute, archiveIndex, fileLength));
                Report(fileLength > 0 ? Math.Min(1.0, absolute / (double)fileLength) : 1.0);

                if (member.Stored > 0 && depth < MaxNestedDepth && IsNestedArchiveHeader(f, absolute))
                {
                    long nestedSize = Math.Min(member.Stored, Math.Max(0, fileLength - absolute));
                    if (nestedSize >= HeaderLen)
                    {
                        try { ReadArchive(absolute, nestedSize, depth + 1); }
                        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { }
                    }
                }
            }
        }

        ReadArchive(0, fileLength, 0);
        Report(1.0);
        return index;
    }

    private static bool IsNestedArchiveHeader(FileStream f, long offset)
    {
        long saved = f.Position;
        try
        {
            f.Seek(offset, SeekOrigin.Begin);
            Span<byte> magic = stackalloc byte[4];
            return AwcFile.ReadExact(f, magic) == 4 && magic.SequenceEqual("9FPR"u8);
        }
        finally
        {
            f.Position = saved;
        }
    }

    private static RpfEntry CreateTocEntry(FileStream f, Rpf9Cipher cipher, Rpf9TocEntry member,
        long absoluteOffset, int archiveIndex, long fileLength)
    {
        long stored = absoluteOffset >= 0 && absoluteOffset <= fileLength
            ? Math.Min(member.Stored, fileLength - absoluteOffset)
            : 0;
        int sampleLength = (int)Math.Min(stored, 4096);
        var sample = new byte[sampleLength];
        int got = 0;
        if (sampleLength > 0)
        {
            f.Seek(absoluteOffset, SeekOrigin.Begin);
            got = AwcFile.ReadExact(f, sample);
        }
        var inspect = sample.AsSpan(0, got).ToArray();

        if (!member.IsResource && member.HasEncryption && member.EncryptionDescriptor != null &&
            cipher.Payload is { IsReady: true } payload)
        {
            payload.TryDecrypt(inspect, member.Size, member.EncryptionDescriptor);
        }

        string kind;
        byte[] head;
        if (member.IsResource)
        {
            kind = "resource";
            head = inspect.AsSpan(0, Math.Min(16, inspect.Length)).ToArray();
        }
        else if (IsZlibHeader(inspect, 0))
        {
            kind = "zlib";
            byte[]? prefix = InflatePrefix(inspect, 16);
            head = prefix is { Length: > 0 } ? prefix : inspect.AsSpan(0, Math.Min(16, inspect.Length)).ToArray();
        }
        else
        {
            head = inspect.AsSpan(0, Math.Min(16, inspect.Length)).ToArray();
            kind = ClassifyStoredHead(inspect, head);
        }

        return new RpfEntry
        {
            Kind = kind,
            Offset = absoluteOffset,
            Stored = stored,
            Size = member.Size,
            ArchiveIndex = archiveIndex,
            Parts = 1,
            Head = head,
            Slot = member.Slot,
            PathHash = member.PathHash,
            IsResource = member.IsResource,
            IsEncrypted = member.HasEncryption,
            HasChunks = member.HasChunks,
            ExtensionCode = member.ExtensionCode,
            ResourceVersion = member.ResourceVersion,
            SystemSize = member.SystemSize,
            GraphicsSize = member.GraphicsSize,
            EncDescriptor = member.EncryptionDescriptor,
        };
    }

    private static string ClassifyStoredHead(ReadOnlySpan<byte> sample, ReadOnlySpan<byte> head)
    {
        if (sample.StartsWith("9FPR"u8)) return "rpf";
        if (sample.StartsWith("ADAT"u8)) return "awc";
        if (sample.StartsWith("KB2"u8)) return "bk2";
        if (sample.StartsWith("BIK"u8)) return "bik";

        ReadOnlySpan<byte> text = head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? head[3..] : head;
        if (!text.IsEmpty && IsAllPrintable(text))
        {
            bool markup = text.StartsWith("<?xml"u8) ||
                (text.Length >= 2 && text[0] == (byte)'<' && char.IsAsciiLetter((char)text[1]));
            return markup ? "xml" : "txt";
        }
        if (sample.Length >= 4)
        {
            string tag = Encoding.ASCII.GetString(sample[..4]);
            if (KnownTags.Contains(tag, StringComparer.Ordinal))
                return tag.ToLowerInvariant();
        }
        return "bin";
    }

    private static bool IsZlibHeader(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset + 2 > data.Length) return false;
        byte cmf = data[offset];
        byte flg = data[offset + 1];
        return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 &&
               ((cmf << 8) | flg) % 31 == 0 && (flg & 0x20) == 0;
    }

    private static byte[]? InflatePrefix(byte[] data, int wanted)
    {
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            using var z = new ZLibStream(ms, CompressionMode.Decompress, leaveOpen: true);
            var output = new byte[wanted];
            int total = 0;
            while (total < wanted)
            {
                int n = z.Read(output, total, wanted - total);
                if (n == 0) break;
                total += n;
            }
            return total > 0 ? output[..total] : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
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
        string leaf;
        if (entry.FromToc)
        {
            string stem = entry.PathHash != 0 ? $"{entry.PathHash:x16}" : $"slot_{entry.Slot}";
            string? ext = Rpf9Extensions.Name(entry.ExtensionCode, index.Platform == "PlayStation 5" ? 'p' : 'z');
            if (string.IsNullOrEmpty(ext))
                ext = kind == "resource" ? ".rsc" : "." + kind;
            leaf = stem + ext;
        }
        else
        {
            leaf = $"{entry.Offset:x12}.{kind}";
        }
        string rel = entry.FromToc ? $"toc/{leaf}" : $"{kind}/{leaf}";
        return entry.ArchiveIndex > 0
            ? $"rpf_{index.Archives[entry.ArchiveIndex].Offset:x12}/{rel}"
            : rel;
    }

    public static byte[] ReadMember(string archivePath, RpfEntry entry, CancellationToken cancellationToken = default)
    {
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var ms = new MemoryStream((int)Math.Min(entry.Size, int.MaxValue));
        CopyMember(fs, archivePath, entry, ms.Write, cancellationToken);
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
                CopyMember(fs, archivePath, entry, outFs.Write, cancellationToken);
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
            if (doc.Mode != "toc" && Rpf9KeySource.FindExecutable(path) is not null)
            {
                return null; // Re-read with the table of contents now that the executable is available.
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
                Slot = e.Length > 7 ? e[7].GetInt32() : -1,
                PathHash = e.Length > 8 ? e[8].GetUInt64() : 0,
                IsResource = e.Length > 9 && e[9].GetBoolean(),
                IsEncrypted = e.Length > 10 && e[10].GetBoolean(),
                HasChunks = e.Length > 11 && e[11].GetBoolean(),
                ExtensionCode = e.Length > 12 ? e[12].GetByte() : (byte)0,
                ResourceVersion = e.Length > 13 ? e[13].GetInt32() : 0,
                SystemSize = e.Length > 14 ? e[14].GetInt64() : 0,
                GraphicsSize = e.Length > 15 ? e[15].GetInt64() : 0,
                EncDescriptor = e.Length > 16 && e[16].ValueKind == JsonValueKind.String
                    ? Convert.FromHexString(e[16].GetString() ?? string.Empty)
                    : null,
            }).ToList();

            return new RpfIndex(path, size, archives, entries)
            {
                Mode = doc.Mode,
                Platform = doc.Platform,
                CipherStamp = doc.CipherStamp,
                FallbackReason = doc.FallbackReason,
            };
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
                Mode = index.Mode,
                Platform = index.Platform,
                CipherStamp = index.CipherStamp,
                FallbackReason = index.FallbackReason,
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
                    JsonSerializer.SerializeToElement(e.Slot),
                    JsonSerializer.SerializeToElement(e.PathHash),
                    JsonSerializer.SerializeToElement(e.IsResource),
                    JsonSerializer.SerializeToElement(e.IsEncrypted),
                    JsonSerializer.SerializeToElement(e.HasChunks),
                    JsonSerializer.SerializeToElement(e.ExtensionCode),
                    JsonSerializer.SerializeToElement(e.ResourceVersion),
                    JsonSerializer.SerializeToElement(e.SystemSize),
                    JsonSerializer.SerializeToElement(e.GraphicsSize),
                    JsonSerializer.SerializeToElement(e.EncDescriptor is null ? null : Convert.ToHexStringLower(e.EncDescriptor)),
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

    private static void CopyMember(Stream f, string archivePath, RpfEntry entry,
        Action<ReadOnlySpan<byte>> sink, CancellationToken cancellationToken)
    {
        long done = 0;
        void Put(ReadOnlySpan<byte> data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            done += data.Length;
            sink(data);
        }

        if (entry.FromToc)
        {
            CopyTocMember(f, archivePath, entry, Put, cancellationToken);
        }
        else if (entry.Kind != "zlib")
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

        if (!entry.FromToc && done != entry.Size)
        {
            throw new RpfError($"Member at {entry.Offset} changed since scan (expected {entry.Size}, got {done}).");
        }
    }

    private static void CopyTocMember(Stream f, string archivePath, RpfEntry entry,
        Action<ReadOnlySpan<byte>> sink, CancellationToken cancellationToken)
    {
        if (entry.Stored <= 0)
        {
            if (entry.Size > 0)
                throw new RpfError($"Member at {entry.Offset} is empty.");
            return;
        }

        // Clear, uncompressed members can be copied directly, including large ones.
        if (!entry.IsResource && !entry.IsEncrypted && entry.Kind != "zlib" && entry.Size <= entry.Stored)
        {
            f.Seek(entry.Offset, SeekOrigin.Begin);
            long left = entry.Size > 0 ? entry.Size : entry.Stored;
            var buf = new byte[1 << 20];
            while (left > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int n = f.Read(buf, 0, (int)Math.Min(left, buf.Length));
                if (n == 0)
                    throw new RpfError($"Member at {entry.Offset} is truncated.");
                left -= n;
                sink(buf.AsSpan(0, n));
            }
            return;
        }

        if (entry.Stored > int.MaxValue)
            throw new RpfError($"Member at {entry.Offset} is too large to transform in memory.");

        f.Seek(entry.Offset, SeekOrigin.Begin);
        var raw = new byte[(int)entry.Stored];
        int read = AwcFile.ReadExact(f, raw);
        if (read != raw.Length)
            Array.Resize(ref raw, read);

        if (entry.IsEncrypted && entry.EncDescriptor is { Length: >= 0x40 } descriptor)
        {
            if (!Rpf9KeySource.TryGetCipher(archivePath, out Rpf9KeySource.LoadedCipher? loaded, out string? error) ||
                loaded?.Cipher.Payload is not { IsReady: true } payload)
            {
                throw new RpfError($"Encrypted member at {entry.Offset} needs the payload cipher data ({error ?? "not found in the executable"}).");
            }

            bool ok;
            if (entry.IsResource && raw.Length > Rpf9Resource.HeaderSize)
                ok = payload.TryDecrypt(raw.AsSpan(Rpf9Resource.HeaderSize), raw.Length - Rpf9Resource.HeaderSize, descriptor);
            else
                ok = payload.TryDecrypt(raw, entry.Size, descriptor);
            if (!ok)
                throw new RpfError($"Unsupported payload encryption for member at {entry.Offset}.");
        }

        if (entry.IsResource)
        {
            byte[]? body = Rpf9Resource.Unpack(raw, entry.SystemSize, entry.GraphicsSize);
            if (body is not null)
            {
                sink(body);
                return;
            }
            throw new RpfError($"Broken resource pages in member at {entry.Offset}.");
        }

        // zlib pages, raw-deflate pages (PS5) and plain members shorter than their decoded size all go
        // through the page unpacker so intermediate raw chunks and an uncompressed tail are kept.
        if (IsZlibHeader(raw, 0) || entry.Kind == "zlib" || entry.Size > raw.Length)
        {
            byte[]? body = Rpf9Resource.Unpack(raw, entry.Size, 0);
            if (body is not null)
            {
                sink(body);
                return;
            }
            if (IsZlibHeader(raw, 0) || entry.Kind == "zlib")
                throw new RpfError($"Broken zlib stream in member at {entry.Offset}.");
        }

        // Stored members are padded on disk; return their exact size when the padding is all there is.
        long take = entry.Size > 0 && entry.Size < raw.Length && raw.Length - entry.Size < 16
            ? entry.Size
            : raw.Length;
        sink(raw.AsSpan(0, (int)take));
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
