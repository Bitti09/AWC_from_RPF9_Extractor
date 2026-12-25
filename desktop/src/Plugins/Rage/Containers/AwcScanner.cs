using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Awc.Plugin.Rage.Containers;

public sealed class AwcStreamInfo
{
    [JsonPropertyName("i")] public int Index { get; set; }
    [JsonPropertyName("id")] public uint Id { get; set; }
    [JsonPropertyName("codec")] public byte Codec { get; set; }
    [JsonPropertyName("ch")] public int Channels { get; set; }
    [JsonPropertyName("sps")] public int SampleRate { get; set; }
    [JsonPropertyName("sec")] public double Seconds { get; set; }
    [JsonPropertyName("hr")] public short Headroom { get; set; }
}

public sealed class AwcItem
{
    [JsonPropertyName("n")] public int Ordinal { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("base")] public long BaseOffset { get; set; }
    [JsonPropertyName("length")] public long? Length { get; set; }
    [JsonPropertyName("blocks")] public int Blocks { get; set; }
    [JsonPropertyName("g")] public int Group { get; set; }
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("tid")] public int? TrackId { get; set; }
    [JsonPropertyName("cues")] public List<JsonElement[]>? Cues { get; set; }
    [JsonPropertyName("streams")] public List<AwcStreamInfo> Streams { get; set; } = [];
}

public sealed record AwcScanResult(List<AwcItem> Items, int TotalAwc, bool FromCache);

/// <summary>
/// Scans .rpf / .awc files for music ADAT containers and 0x76-based sound banks, and reads/writes
/// the v8 scan cache (additive on the v7 format the Python AWC-Tool / AWC-Radio apps use).
/// </summary>
public static class AwcScanner
{
    private const int ScanChunk = 64 * 1024 * 1024;
    private const long GroupGap = 0x10000;

    /// <summary>
    /// v8: bank containers (0x76-based speech / score / SFX banks) are listed alongside the music
    /// AWCs with their codec ids. The Python tools still read/write v7 caches; a v8 file simply
    /// makes them rescan once.
    /// </summary>
    private const int CacheVersion = 8;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class ScanCacheDocument
    {
        [JsonPropertyName("v")] public int Version { get; set; }
        [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("mtime")] public long Mtime { get; set; }
        [JsonPropertyName("total")] public int Total { get; set; }
        [JsonPropertyName("items")] public List<AwcItem> Items { get; set; } = [];
    }

    /// <summary>
    /// Rejects obvious non-audio raw-scan false positives (such as codec bytes 0x41 / 0xAD from
    /// stray ADAT-like sequences in non-audio archives) while keeping all known AWC codecs (0x00..0x10).
    /// </summary>
    public static bool IsPlausibleCodec(byte codec) => codec <= 0x10;

    public static AwcItem ItemFromAwc(AwcFile awc, int ordinal)
    {
        var item = new AwcItem
        {
            Ordinal = ordinal,
            Name = awc.Name,
            Path = awc.FilePath,
            BaseOffset = awc.BaseOffset,
            Length = awc.Size,
            Blocks = awc.NumberOfBlocks,
            TrackId = awc.TrackId,
            Streams = awc.Streams
                .Where(s => IsPlausibleCodec(s.Codec))
                .Select(s => new AwcStreamInfo
                {
                    Index = s.Index,
                    Id = s.Id,
                    Codec = s.Codec,
                    Channels = s.OpusChannels,
                    SampleRate = s.SampleRate,
                    Seconds = Math.Round(s.EstimatedSeconds, 2),
                    Headroom = s.Headroom,
                }).ToList(),
        };

        if (awc.Cues.Count > 0)
        {
            item.Cues = awc.Cues.Select(c => new[]
            {
                JsonSerializer.SerializeToElement(Math.Round(c.Seconds, 2)),
                JsonSerializer.SerializeToElement(c.TrackId),
            }).ToList();
        }

        return item;
    }

    public static (List<AwcItem> Items, int TotalAwc) ScanContainer(
        string path,
        Action<double, int, int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long size = new FileInfo(path).Length;
        string baseName = Path.GetFileNameWithoutExtension(path);
        var items = new List<AwcItem>();
        int total = 0;
        long lastHit = -1;
        long pos = 0;

        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var g = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[Math.Min(ScanChunk, Math.Max(4096, size))];
        ReadOnlySpan<byte> adat = "ADAT"u8;

        while (pos < size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            f.Seek(pos, SeekOrigin.Begin);
            int got = AwcFile.ReadExact(f, buf.AsSpan(0, (int)Math.Min(buf.Length, size - pos)));
            if (got <= 0)
            {
                break;
            }

            var span = buf.AsSpan(0, got);
            bool jumped = false;
            int idx = span.IndexOf(adat);
            while (idx != -1)
            {
                long a = pos + idx;
                if (a > lastHit)
                {
                    lastHit = a;
                    var probed = ProbeAdat(g, a, size);
                    if (probed.HasValue)
                    {
                        total++;
                        AwcFile? awc = null;
                        try
                        {
                            awc = new AwcFile(path, a, probed.Value, $"{baseName}_{total}_at_{a:X16}", g, size);
                            var candidate = ItemFromAwc(awc, total);
                            if (candidate.Streams.Count > 0)
                                items.Add(candidate);
                        }
                        catch (Exception ex) when (ex is AwcError or IOException or InvalidOperationException or ArgumentException)
                        {
                            // Non-music (SFX/speech) or corrupt AWC — try the general bank probe.
                        }

                        if (awc is null && AwcBankFile.Probe(g, a, size, out long bankLen))
                        {
                            try
                            {
                                var bank = new AwcBankFile(path, a, bankLen, $"{baseName}_{total}_at_{a:X16}", g, size);
                                items.Add(bank.ToItem(total));
                                awc = null;
                                long bankEnd = a + bank.Size;
                                if (bankEnd > lastHit)
                                {
                                    lastHit = bankEnd - 1;
                                    long nextAt = bankEnd;
                                    if (nextAt >= pos + got)
                                    {
                                        pos = nextAt;
                                        jumped = true;
                                        break;
                                    }

                                    int nextRel = (int)(nextAt - pos);
                                    int sub = span[nextRel..].IndexOf(adat);
                                    idx = sub == -1 ? -1 : nextRel + sub;
                                    continue;
                                }
                            }
                            catch (Exception ex) when (ex is AwcError or IOException or InvalidOperationException or ArgumentException)
                            {
                                // Corrupt bank — keep scanning.
                            }
                        }

                        if (awc is not null && awc.Size > 4)
                        {
                            lastHit = a + awc.Size - 1;
                            long nextAt = a + awc.Size;
                            if (nextAt >= pos + got)
                            {
                                pos = nextAt;
                                jumped = true;
                                break;
                            }

                            int nextRel = (int)(nextAt - pos);
                            int sub = span[nextRel..].IndexOf(adat);
                            idx = sub == -1 ? -1 : nextRel + sub;
                            continue;
                        }
                    }
                }

                int next = idx + 1;
                if (next >= got)
                {
                    break;
                }
                int found = span[next..].IndexOf(adat);
                idx = found == -1 ? -1 : next + found;
            }

            if (!jumped)
            {
                pos += Math.Max(1, got - 3);
            }

            progress?.Invoke(Math.Min(1.0, pos / (double)Math.Max(1, size)), items.Count, total);
        }

        return (items, total);
    }

    public static int AddGroups(List<AwcItem> items)
    {
        AwcItem? prev = null;
        int g = 0;
        foreach (var it in items.OrderBy(x => x.BaseOffset))
        {
            if (prev is null
                || it.BaseOffset - (prev.BaseOffset + (prev.Length ?? 0)) >= GroupGap
                || it.Ordinal - prev.Ordinal != 1)
            {
                g++;
            }

            it.Group = g;
            prev = it;
        }

        return g;
    }

    public static string GetCacheFilePath(string archivePath)
    {
        string dir = Awc.Core.Storage.AppPaths.Default.ScansCacheDir;
        Directory.CreateDirectory(dir);
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(archivePath).ToLowerInvariant()));
        return Path.Combine(dir, Convert.ToHexStringLower(hash) + ".json");
    }

    public static AwcScanResult ScanContainerCached(
        string path,
        Action<double, int, int>? progress = null,
        CancellationToken cancellationToken = default,
        bool useCache = true)
    {
        var fi = new FileInfo(path);
        long size = fi.Length;
        long mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
        string cf = GetCacheFilePath(path);

        if (useCache && File.Exists(cf))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<ScanCacheDocument>(File.ReadAllText(cf, Encoding.UTF8), JsonOptions);
                if (doc is not null && doc.Version == CacheVersion && doc.Size == size && doc.Mtime == mtime)
                {
                    foreach (var it in doc.Items)
                    {
                        it.Path = path;
                    }
                    AddGroups(doc.Items);
                    return new AwcScanResult(doc.Items, doc.Total, FromCache: true);
                }
            }
            catch
            {
                // Ignore corrupt cache and rescan.
            }
        }

        var (items, total) = ScanContainer(path, progress, cancellationToken);
        AddGroups(items);
        try
        {
            var doc = new ScanCacheDocument
            {
                Version = CacheVersion,
                Path = path,
                Size = size,
                Mtime = mtime,
                Total = total,
                Items = items,
            };
            File.WriteAllText(cf, JsonSerializer.Serialize(doc, JsonOptions), Encoding.UTF8);
        }
        catch
        {
            // Non-fatal if cache cannot be written.
        }

        return new AwcScanResult(items, total, FromCache: false);
    }

    private static long? ProbeAdat(Stream g, long pos, long containerSize)
    {
        g.Seek(pos, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[0x10];
        if (AwcFile.ReadExact(g, hdr) < 0x10 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            return null;
        }

        ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..6]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..8]);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        uint infoOffU = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);
        if (ver != 1 || n is < 1 or > 65536 || infoOffU < 0x10 || infoOffU > (uint)Math.Min(AwcFile.MaxAwcHeader, containerSize - pos))
        {
            return null;
        }

        int infoOff = (int)infoOffU;
        var head = new byte[infoOff];
        hdr.CopyTo(head);
        int got = 0x10 + AwcFile.ReadExact(g, head.AsSpan(0x10));
        if (got < 0x20)
        {
            return null;
        }

        // Flag-driven header parse first so stream ID bytes can never masquerade as chunk tags
        // (e.g. a 0x48/0x55/0xA3/0xBD byte inside a stream ID inflating the probed size by hundreds of MB).
        if (got >= infoOff && AwcHeader.TryParse(head.AsSpan(0, got), out var parsed) && parsed is not null)
        {
            long parsedEnd = infoOff;
            foreach (var streamChunks in parsed.Streams)
            {
                foreach (var ch in streamChunks)
                {
                    if (ch.Offset >= infoOff && pos + ch.Offset + (long)ch.Size <= containerSize)
                    {
                        parsedEnd = Math.Max(parsedEnd, ch.Offset + (long)ch.Size);
                    }
                }
            }

            if (parsedEnd > infoOff)
            {
                return parsedEnd;
            }
        }

        long end = 0;
        foreach (var (start, limit, step) in AwcFile.GetChunkPlaces(flags, n, Math.Min(infoOff, got)))
        {
            end = 0;
            bool has48 = false, has55 = false;
            for (int i = start; i < limit; i += step)
            {
                if (i < 0 || i + 8 > got)
                {
                    continue;
                }

                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(i, 8));
                byte tag = (byte)(v >> 56);
                long off = (long)(v & 0x0FFFFFFF);
                long size = (long)((v >> 28) & 0x0FFFFFFF);
                if (AwcFile.IsBlockChunkTag(tag) && off >= infoOff && pos + off + size <= containerSize)
                {
                    end = Math.Max(end, off + size);
                    if (tag == 0x48) has48 = true;
                    if (tag == 0x55) has55 = true;
                }
            }

            if (has48 && has55)
            {
                break;
            }
        }

        return end > 0 ? end : null;
    }
}
