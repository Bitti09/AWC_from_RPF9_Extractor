using System.Buffers.Binary;

namespace Awc.Core.Containers;

public sealed class AwcError(string message) : Exception(message);

public readonly record struct AwcCue(double Seconds, int TrackId);

public sealed class AwcStream
{
    public int Index { get; }
    public uint Id { get; }
    public int SampleRate { get; }
    public byte Codec { get; }
    public int OpusChannels { get; set; } = 2;
    public uint HeaderSamples { get; set; }
    public short Headroom { get; set; }
    public double EstimatedSeconds { get; set; }

    public AwcStream(int index, uint id, int sampleRate, byte codec)
    {
        Index = index;
        Id = id;
        SampleRate = sampleRate;
        Codec = codec;
    }

    public string CodecName => Codec switch
    {
        0x00 or 0x01 => "PCM",
        0x02 => "Float32",
        0x04 => "IMA-ADPCM",
        0x05 => "XMA2",
        0x07 => "MPEG",
        0x08 => "Vorbis",
        0x0B => "Opus",
        0x0C or 0x10 => "DSP",
        0x0D => "Opus (RDR)",
        0x0F => "ATRAC9",
        0x11 => "MS-ADPCM",
        _ => $"0x{Codec:X2}",
    };

    public bool IsSupported => Codec == AwcConstants.OpusCodecId;
}

/// <summary>
/// Multichannel music AWC container (standalone file or slice inside an RPF9 archive).
/// </summary>
public sealed class AwcFile
{
    public const byte MusicFlags = 0x25;
    public const int MaxAwcHeader = 4 << 20;

    public string FilePath { get; }
    public long BaseOffset { get; }
    public long Size { get; }
    public string Name { get; }

    public uint BlockCount { get; private set; }
    public int BlockSize { get; private set; }
    public int DataOffset { get; private set; }
    public long DataSize { get; private set; }
    public int NumberOfBlocks { get; private set; }
    public bool IsTruncated { get; private set; }

    public List<AwcStream> Streams { get; } = [];
    public int? TrackId { get; private set; }
    public List<AwcCue> Cues { get; } = [];

    public string Key => $"{FilePath}@{BaseOffset}";

    public AwcFile(string path, long baseOffset = 0, long? length = null, string? name = null, Stream? stream = null, long? fileSize = null)
    {
        FilePath = path;
        BaseOffset = baseOffset;
        long total = fileSize ?? new FileInfo(path).Length;
        Size = length.HasValue ? Math.Min(length.Value, total - baseOffset) : (total - baseOffset);
        Name = name ?? System.IO.Path.GetFileName(path);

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

    internal static IEnumerable<(int Start, int End, int Step)> GetChunkPlaces(ushort flags, uint count, int infoOff)
    {
        yield return (0x10, infoOff - 7, 4);
        if ((flags & 0xFF) == MusicFlags && (count & 1) == 1)
        {
            yield return (20 + 10 * (int)count, infoOff - 7, 8);
        }
    }

    internal static bool IsBlockChunkTag(byte tag) => tag is 0x48 or 0x55 or 0xA3 or 0xBD;

    private void ParseHandle(Stream f)
    {
        f.Seek(BaseOffset, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[0x10];
        if (ReadExact(f, hdr) < 0x10 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            throw new AwcError("Not an AWC (ADAT) container.");
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..]);
        uint infoOffU = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..]);
        if (infoOffU < 0x10 || infoOffU > (uint)Math.Min(MaxAwcHeader, Size))
        {
            throw new AwcError("Invalid AWC header length.");
        }

        int infoOff = (int)infoOffU;
        var head = new byte[infoOff];
        hdr.CopyTo(head);
        if (ReadExact(f, head.AsSpan(0x10)) < infoOff - 0x10)
        {
            throw new AwcError("Truncated AWC header.");
        }

        Dictionary<byte, (int Offset, int Size)>? chunks = null;
        foreach (var (start, end, step) in GetChunkPlaces(flags, count, infoOff))
        {
            var candidate = new Dictionary<byte, (int Offset, int Size)>();
            for (int i = start; i < end; i += step)
            {
                if (i < 0 || i + 8 > head.Length)
                {
                    continue;
                }

                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(i, 8));
                byte tag = (byte)(v >> 56);
                int off = (int)(v & 0x0FFFFFFF);
                int size = (int)((v >> 28) & 0x0FFFFFFF);
                if (IsBlockChunkTag(tag) && off >= infoOff && off < Size + 0x10000000L)
                {
                    candidate.TryAdd(tag, (off, size));
                }
            }

            if (candidate.ContainsKey(0x48) && candidate.ContainsKey(0x55))
            {
                chunks = candidate;
                break;
            }
        }

        if (chunks is null)
        {
            throw new AwcError("AWC is not a multichannel music container.");
        }

        var fmtChunk = chunks[0x48];
        if (fmtChunk.Size < 12)
        {
            throw new AwcError("Invalid AWC format chunk.");
        }

        var fmt = new byte[fmtChunk.Size];
        f.Seek(BaseOffset + fmtChunk.Offset, SeekOrigin.Begin);
        if (ReadExact(f, fmt) < 12)
        {
            throw new AwcError("Truncated AWC format chunk.");
        }

        BlockCount = BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(0, 4));
        BlockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(4, 4));
        int nch = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(8, 4));
        if (nch <= 0 || nch > 32 || BlockSize <= 0 || fmt.Length < 12 + 16 * nch)
        {
            throw new AwcError("Invalid AWC stream count or block size.");
        }

        var dataChunk = chunks[0x55];
        DataOffset = dataChunk.Offset;
        DataSize = Math.Min(dataChunk.Size, Math.Max(0, Size - DataOffset));

        for (int c = 0; c < nch; c++)
        {
            var entry = fmt.AsSpan(12 + 16 * c, 16);
            uint sid = BinaryPrimitives.ReadUInt32LittleEndian(entry[0..4]);
            uint samples = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..8]);
            short headroom = BinaryPrimitives.ReadInt16LittleEndian(entry[8..10]);
            ushort sps = BinaryPrimitives.ReadUInt16LittleEndian(entry[10..12]);
            byte codec = entry[12];
            Streams.Add(new AwcStream(c, sid, sps, codec)
            {
                HeaderSamples = samples,
                Headroom = headroom,
            });
        }

        NumberOfBlocks = (int)((DataSize + BlockSize - 1) / BlockSize);
        IsTruncated = DataSize < dataChunk.Size;

        Estimate(f);
        if (chunks.TryGetValue(0xBD, out var cueChunk))
        {
            ReadCues(f, cueChunk.Offset, cueChunk.Size);
        }
    }

    private void ReadCues(Stream f, int offset, int size)
    {
        if (size < 16 || size > 0x100000 || offset + size > Size)
        {
            return;
        }

        var buf = new byte[size];
        f.Seek(BaseOffset + offset, SeekOrigin.Begin);
        int got = ReadExact(f, buf);
        var events = new List<AwcCue>();
        for (int i = 0; i <= got - 16; i += 16)
        {
            uint typ = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i, 4));
            float val = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(i + 4, 4));
            uint ts = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i + 8, 4));
            if (typ == AwcConstants.TrackIdEventHash && !float.IsNaN(val) && val >= 0 && val < 1e7f)
            {
                events.Add(new AwcCue(ts / 48000.0, (int)Math.Round(val)));
            }
        }

        if (events.Count == 1)
        {
            TrackId = events[0].TrackId;
        }
        else if (events.Count >= 2)
        {
            Cues.AddRange(events);
        }
    }

    private void Estimate(Stream f)
    {
        int nch = Streams.Count;
        var totals = new double[nch];
        bool needBlocks = Streams.Any(s => s.HeaderSamples == 0);
        if (needBlocks)
        {
            var raw = new byte[0x18 * nch];
            for (int b = 0; b < NumberOfBlocks; b++)
            {
                long off = DataOffset + (long)b * BlockSize;
                f.Seek(BaseOffset + off, SeekOrigin.Begin);
                if (ReadExact(f, raw) < raw.Length)
                {
                    break;
                }

                long avail = Math.Min(BlockSize, DataOffset + DataSize - off);
                double frac = avail >= BlockSize ? 1.0 : avail / (double)BlockSize;
                for (int c = 0; c < nch; c++)
                {
                    totals[c] += BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0x18 * c + 0x0C, 4)) * frac;
                }
            }
        }

        long blkLen = Math.Min(BlockSize, DataSize);
        int hdrLen = 0x18 * nch;
        var hdr = new byte[(int)Math.Min(hdrLen, Math.Max(0, blkLen))];
        f.Seek(BaseOffset + DataOffset, SeekOrigin.Begin);
        int gotHdr = ReadExact(f, hdr);

        if (gotHdr >= hdrLen)
        {
            var ents = new int[nch];
            int entSum = 0;
            for (int c = 0; c < nch; c++)
            {
                ents[c] = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0x18 * c + 4, 4));
                entSum += ents[c];
            }

            long pos = ((hdrLen + 4L * entSum) + 0x7FF) & ~0x7FFL;
            Span<byte> pkt = stackalloc byte[3];
            for (int c = 0; c < nch; c++)
            {
                var st = Streams[c];
                if (ents[c] > 0 && pos + 3 <= blkLen)
                {
                    f.Seek(BaseOffset + DataOffset + pos, SeekOrigin.Begin);
                    if (ReadExact(f, pkt) == 3 && BinaryPrimitives.ReadUInt16LittleEndian(pkt[..2]) > 0)
                    {
                        st.OpusChannels = (pkt[2] & 4) != 0 ? 2 : 1;
                    }
                }

                double denom = st.SampleRate * (double)st.OpusChannels;
                st.EstimatedSeconds = denom > 0
                    ? (st.HeaderSamples > 0 ? st.HeaderSamples : totals[c]) / denom
                    : 0.0;
                pos += (long)ents[c] * 0x800;
            }
        }
        else
        {
            for (int c = 0; c < nch; c++)
            {
                var st = Streams[c];
                double denom = st.SampleRate * (double)st.OpusChannels;
                st.EstimatedSeconds = denom > 0
                    ? (st.HeaderSamples > 0 ? st.HeaderSamples : totals[c]) / denom
                    : 0.0;
            }
        }
    }

    public void Feed(
        IReadOnlyDictionary<int, OggOpusWriter> writers,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int nch = Streams.Count;
        using var f = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var blk = new byte[BlockSize];
        var ents = new int[nch];

        for (int b = 0; b < NumberOfBlocks; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long off = DataOffset + (long)b * BlockSize;
            int toRead = (int)Math.Min(BlockSize, DataOffset + DataSize - off);
            f.Seek(BaseOffset + off, SeekOrigin.Begin);
            int got = ReadExact(f, blk.AsSpan(0, toRead));
            if (got < 0x18 * nch)
            {
                break;
            }

            int entSum = 0;
            bool corrupt = false;
            for (int c = 0; c < nch; c++)
            {
                int e = BinaryPrimitives.ReadInt32LittleEndian(blk.AsSpan(0x18 * c + 4, 4));
                if (e < 0 || e > 4096)
                {
                    corrupt = true;
                    break;
                }
                ents[c] = e;
                entSum += e;
            }

            if (corrupt)
            {
                break;
            }

            int pos = ((0x18 * nch + 4 * entSum) + 0x7FF) & ~0x7FF;
            for (int c = 0; c < nch; c++)
            {
                if (writers.TryGetValue(c, out var writer))
                {
                    for (int e = 0; e < ents[c]; e++)
                    {
                        int entStart = pos + e * 0x800;
                        if (entStart >= got)
                        {
                            break;
                        }

                        int entLen = Math.Min(0x800, got - entStart);
                        var ent = blk.AsSpan(entStart, entLen);
                        int p = 0;
                        while (p + 2 <= ent.Length)
                        {
                            ushort n = BinaryPrimitives.ReadUInt16LittleEndian(ent.Slice(p, 2));
                            if (n == 0 || p + 2 + n > ent.Length)
                            {
                                break;
                            }

                            writer.Add(ent.Slice(p + 2, n));
                            p += 2 + n;
                        }
                    }
                }

                pos += ents[c] * 0x800;
            }

            progress?.Invoke((b + 1) / (double)NumberOfBlocks);
        }
    }

    public Dictionary<int, double> Extract(
        IReadOnlyDictionary<int, string> jobs,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>>? tags = null,
        bool applyHeadroom = true)
    {
        foreach (int idx in jobs.Keys)
        {
            if (!Streams[idx].IsSupported)
            {
                throw new AwcError($"Unsupported codec: {Streams[idx].CodecName}");
            }
        }

        var writers = new Dictionary<int, OggOpusWriter>(jobs.Count);
        foreach (var (idx, outPath) in jobs)
        {
            var st = Streams[idx];
            IReadOnlyDictionary<string, string>? stTags = null;
            tags?.TryGetValue(idx, out stTags);
            short gain = applyHeadroom ? OggOpusWriter.HeadroomToOpusGain(st.Headroom) : (short)0;
            writers[idx] = new OggOpusWriter(outPath, (uint)(0x4157 + idx), st.SampleRate, stTags, gain);
        }

        bool ok = false;
        try
        {
            Feed(writers, progress, cancellationToken);
            ok = true;
        }
        finally
        {
            foreach (var w in writers.Values)
            {
                w.Dispose();
            }

            if (!ok)
            {
                foreach (var outPath in jobs.Values)
                {
                    try { File.Delete(outPath); } catch { /* ignore */ }
                }
            }
        }

        return writers.ToDictionary(kv => kv.Key, kv => kv.Value.Seconds);
    }

    public static double JoinStreams(
        IReadOnlyList<(AwcFile Awc, int StreamIndex)> parts,
        string outputPath,
        CancellationToken cancellationToken = default,
        bool applyHeadroom = true)
    {
        if (parts.Count == 0)
        {
            return 0.0;
        }

        foreach (var (awc, idx) in parts)
        {
            if (!awc.Streams[idx].IsSupported)
            {
                throw new AwcError($"Unsupported codec: {awc.Streams[idx].CodecName}");
            }
        }

        var first = parts[0].Awc.Streams[parts[0].StreamIndex];
        short gain = applyHeadroom ? OggOpusWriter.HeadroomToOpusGain(first.Headroom) : (short)0;
        using var writer = new OggOpusWriter(outputPath, 0x4157, first.SampleRate, outputGain: gain);
        bool ok = false;
        try
        {
            foreach (var (awc, idx) in parts)
            {
                awc.Feed(new Dictionary<int, OggOpusWriter> { [idx] = writer }, cancellationToken: cancellationToken);
            }
            ok = true;
            return writer.Seconds;
        }
        finally
        {
            writer.Dispose();
            if (!ok)
            {
                try { File.Delete(outputPath); } catch { /* ignore */ }
            }
        }
    }

    internal static int ReadExact(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        return total;
    }
}
