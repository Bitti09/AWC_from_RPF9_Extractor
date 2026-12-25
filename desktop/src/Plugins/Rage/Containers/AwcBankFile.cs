using System.Buffers.Binary;
using Awc.Plugin.Rage.Hashing;
using Awc.Core;

namespace Awc.Plugin.Rage.Containers;

/// <summary>
/// A <c>0x76</c>-based AWC sound bank: every stream carries its own format chunk (<c>0x76</c>,
/// all three documented forms) and a data chunk (<c>0x55</c>). This covers speech containers
/// (flag byte 0x02), interactive score banks (0x21 / 0x61) and plain SFX banks, with every codec
/// id — Opus packets in 2 KiB blocks, PCM16 / Float32 raw sample data, XMA2.
/// </summary>
public sealed class AwcBankFile
{
    public string FilePath { get; }
    public long BaseOffset { get; }
    public long Size { get; private set; }
    public string Name { get; }
    public ushort Flags { get; private set; }
    public List<AwcStream> Streams { get; } = [];

    /// <summary>All <c>0xBD</c> markers of the bank (bank-level chunk), with resolved known names.</summary>
    public List<AwcMarker> Markers { get; } = [];

    /// <summary>Paired region markers (start sample, end sample) in 48 kHz frames.</summary>
    public List<(uint StartSample, uint EndSample)> Regions { get; } = [];

    /// <summary>Per-stream 0x55 data chunk (offset in the file, size).</summary>
    public List<(long Offset, long Size)> Data { get; } = [];

    public AwcHeader? Header { get; private set; }

    public AwcBankFile(string path, long baseOffset = 0, long? length = null, string? name = null, Stream? stream = null, long? fileSize = null)
    {
        FilePath = path;
        BaseOffset = baseOffset;
        long total = fileSize ?? new FileInfo(path).Length;
        Size = length.HasValue ? Math.Min(length.Value, total - baseOffset) : (total - baseOffset);
        Name = name ?? Path.GetFileName(path);

        if (stream is not null)
        {
            ParseHandle(stream);
        }
        else
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            ParseHandle(fs);
        }
    }

    private void ParseHandle(Stream f)
    {
        f.Seek(BaseOffset, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[16];
        if (AwcFile.ReadExact(f, hdr) < 16 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            throw new AwcError("Not an AWC container.");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..]);
        Flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..]);
        uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..]);
        if (version != 1
            || count is < 1 or > 20_000
            || headerLen < 16
            || headerLen > AwcFile.MaxAwcHeader
            || headerLen > (uint)Size)
        {
            throw new AwcError("Invalid bank AWC header.");
        }

        var head = new byte[headerLen];
        f.Seek(BaseOffset, SeekOrigin.Begin);
        if (AwcFile.ReadExact(f, head) < headerLen)
        {
            throw new AwcError("Truncated bank AWC header.");
        }

        if (!AwcHeader.TryParse(head, out var header) || header is null)
        {
            throw new AwcError("Unsupported bank AWC header layout.");
        }

        Header = header;
        long stop = headerLen;
        var markersChunk = header.Streams
            .SelectMany(c => c)
            .FirstOrDefault(c => c.Type == 0xBD && c.Size is >= 16 and <= 0x100000 && c.Offset + (long)c.Size <= Size);
        if (markersChunk.Size >= 16)
        {
            var buf = new byte[markersChunk.Size];
            f.Seek(BaseOffset + markersChunk.Offset, SeekOrigin.Begin);
            if (AwcFile.ReadExact(f, buf) == markersChunk.Size)
            {
                var (markers, regions, _, _) = AwcMarkerTable.Parse(buf);
                Markers.AddRange(markers);
                Regions.AddRange(regions);
            }
        }

        for (int n = 0; n < header.Streams.Length; n++)
        {
            (int Offset, int Size)? fmtChunk = null;
            (int Offset, int Size)? dataChunk = null;
            var st = new AwcStream(n, header.StreamId(n), 0, 0);
            st._chunks.AddRange(header.Streams[n]);

            foreach (var chunk in header.Streams[n])
            {
                if (chunk.Offset + (long)chunk.Size > Size)
                {
                    throw new AwcError("Bank chunk out of range.");
                }

                switch (chunk.Type)
                {
                    case 0x76:
                        fmtChunk = (chunk.Offset, chunk.Size);
                        break;
                    case 0x55:
                        dataChunk = (chunk.Offset, chunk.Size);
                        break;
                    case 0xA3:
                        if (chunk.Size is >= 4 and <= 0x100000)
                        {
                            var data = new byte[chunk.Size];
                            f.Seek(BaseOffset + chunk.Offset, SeekOrigin.Begin);
                            if (AwcFile.ReadExact(f, data) == chunk.Size)
                            {
                                st.SeekTableChunk = AwcChunkData.ParseSeekTable(data);
                            }
                        }

                        break;
                    default:
                        if (Array.IndexOf(AwcFile.KeptRawChunkTags, chunk.Type) >= 0
                            && chunk.Size is > 0 and <= (1 << 20))
                        {
                            var data = new byte[chunk.Size];
                            f.Seek(BaseOffset + chunk.Offset, SeekOrigin.Begin);
                            if (AwcFile.ReadExact(f, data) == chunk.Size)
                            {
                                st._rawChunks.Add(new AwcRawChunk(chunk.Type, data));
                            }
                        }

                        break;
                }

                stop = Math.Max(stop, chunk.Offset + (long)chunk.Size);
            }

            if (!fmtChunk.HasValue || !dataChunk.HasValue || fmtChunk.Value.Size < 20)
            {
                // Some banks carry placeholder streams whose only chunk is an unknown type
                // (observed: a lone 0x68). Skipping them keeps the other streams readable
                // instead of failing the whole container (live-archive finding, plan 7b).
                AwcLog.Info($"{Name}: bank stream {n} has no usable 0x76/0x55 chunk pair; skipping it");
                continue;
            }

            var form = new byte[fmtChunk.Value.Size];
            f.Seek(BaseOffset + fmtChunk.Value.Offset, SeekOrigin.Begin);
            if (AwcFile.ReadExact(f, form) < 20)
            {
                throw new AwcError("Truncated bank format chunk.");
            }

            var format = AwcFormatInfo.Parse(form);
            st.Format = format;
            st.SampleRate = format.SampleRate;
            st.Codec = format.Codec;
            st.Headroom = format.Headroom;
            st.HeaderSamples = format.SampleCount;
            if (format.Channels is 1 or 2)
            {
                st.OpusChannels = format.Channels;
                st.DeclaredChannels = format.Channels;
            }
            else
            {
                st.OpusChannels = 1;
            }

            st.EstimatedSeconds = format.SampleRate > 0
                ? format.SampleCount / (double)format.SampleRate
                : 0.0;

            Streams.Add(st);
            Data.Add(dataChunk.Value);
        }

        Size = stop;
    }

    /// <summary>Whether a bank container starts at <paramref name="pos"/>; returns its length.</summary>
    public static bool Probe(Stream g, long pos, long containerSize, out long length)
    {
        length = 0;
        g.Seek(pos, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[16];
        if (AwcFile.ReadExact(g, hdr) < 16 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..]);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..]);
        uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..]);
        if (version != 1
            || n is < 1 or > 20_000
            || headerLen < 32
            || headerLen > AwcFile.MaxAwcHeader
            || pos + headerLen > containerSize)
        {
            return false;
        }

        var head = new byte[headerLen];
        hdr.CopyTo(head);
        if (AwcFile.ReadExact(g, head.AsSpan(16)) < headerLen - 16)
        {
            return false;
        }

        if (!AwcHeader.TryParse(head, out var header) || header is null)
        {
            return false;
        }

        long stop = 0;
        int good = 0;
        for (int k = 0; k < header.Streams.Length; k++)
        {
            bool hasFmt = false, hasData = false;
            foreach (var chunk in header.Streams[k])
            {
                if (chunk.Size < 0 || pos + chunk.Offset + (long)chunk.Size > containerSize)
                {
                    return false;
                }

                if (chunk.Type == 0x76 && chunk.Size is >= 20 and <= 256) hasFmt = true;
                if (chunk.Type == 0x55) hasData = true;
                stop = Math.Max(stop, chunk.Offset + (long)chunk.Size);
            }

            // Placeholder streams with only unknown chunks (a lone 0x68) are skipped by the
            // parser; the container stays readable as long as one real stream exists.
            if (hasFmt && hasData) good++;
        }

        if (good == 0)
        {
            return false;
        }

        length = Math.Max(stop, headerLen);
        return length > 4;
    }

    /// <summary>Scan item for this bank (kind "bank").</summary>
    public AwcItem ToItem(int ordinal)
    {
        var item = new AwcItem
        {
            Kind = "bank",
            Ordinal = ordinal,
            Name = Name,
            Path = FilePath,
            BaseOffset = BaseOffset,
            Length = Size,
            Blocks = 0,
            Streams = Streams.Select(s => new AwcStreamInfo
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
        return item;
    }
}
