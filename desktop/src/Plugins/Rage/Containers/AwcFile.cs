using System.Buffers.Binary;
using Awc.Core.Audio;
using Awc.Core.Games;
using Awc.Plugin.Rage.Hashing;
using Awc.Plugin.Rage;
using Awc.Core;

namespace Awc.Plugin.Rage.Containers;

public sealed class AwcError(string message) : Exception(message);

public sealed record AwcCue(double Seconds, int TrackId) : AudioCue(Seconds, TrackId);

/// <summary>A kept raw chunk payload (0x36 peak, 0xB2 metadata, 0x5C animation, …).</summary>
public sealed record AwcRawChunk(byte Type, byte[] Data) : AudioRawChunk(Type, Data);

public sealed class AwcStream : IAudioEntry
{
    public int Index { get; }
    public uint Id { get; }
    public int SampleRate { get; internal set; }
    public byte Codec { get; internal set; }
    public int OpusChannels { get; set; } = 2;

    /// <summary>
    /// Channel count declared by the container (0x48 entry byte 0x0D or 0x76 byte 0x1D);
    /// 0 when the count was only derived from the first packet's TOC stereo bit.
    /// </summary>
    public int DeclaredChannels { get; internal set; }

    public uint HeaderSamples { get; set; }
    public short Headroom { get; set; }
    public double EstimatedSeconds { get; set; }

    /// <summary>Typed <c>0x76</c> format chunk of this stream, when its chunk map carries one.</summary>
    public AwcFormatInfo? Format { get; set; }

    /// <summary>The stream's full chunk map (exact when the flag-driven header parse succeeded).</summary>
    public IReadOnlyList<AwcChunk> Chunks => _chunks;

    internal readonly List<AwcChunk> _chunks = [];

    /// <summary>Raw payloads of the non-audio chunks kept on this stream (0x36, 0xB2, 0x5C, …).</summary>
    public IReadOnlyList<AwcRawChunk> RawChunks => _rawChunks;

    /// <summary>Adds a raw chunk payload (used by the readers and by tooling).</summary>
    public void AddRawChunk(AwcRawChunk chunk) => _rawChunks.Add(chunk);

    internal readonly List<AwcRawChunk> _rawChunks = [];

    /// <summary>The <c>0xA3</c> seek table payload (u32 sample positions), when present.</summary>
    public uint[]? SeekTableChunk { get; internal set; }

    public uint LoopPoint => Format?.LoopPoint ?? 0;
    public ushort LoopBegin => Format?.LoopBegin ?? 0;
    public ushort LoopEnd => Format?.LoopEnd ?? 0;
    public byte PlayBegin => Format?.PlayBegin ?? 0;
    public ushort PlayEnd => Format?.PlayEnd ?? 0;
    public uint? Peak
    {
        get
        {
            if (Format?.Peak is { } formatPeak && IsUsablePeak(formatPeak))
            {
                return formatPeak;
            }

            foreach (var chunk in _rawChunks)
            {
                if (chunk.Type == 0x36 && chunk.Data.Length >= 4)
                {
                    uint raw = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Data);
                    if (IsUsablePeak(raw))
                    {
                        return raw;
                    }
                }
            }

            return Format?.Peak;
        }
    }

    private static bool IsUsablePeak(uint raw)
    {
        float f = BitConverter.Int32BitsToSingle(unchecked((int)raw));
        return float.IsFinite(f) && f > 0f && f <= 8f;
    }

    public AwcStream(int index, uint id, int sampleRate, byte codec)
    {
        Index = index;
        Id = id;
        SampleRate = sampleRate;
        Codec = codec;
    }

    public string Name => Id.ToString("X8");

    public int Channels => OpusChannels;

    public AudioLoopInfo Loop => new(LoopPoint, LoopBegin, LoopEnd, PlayBegin, PlayEnd);

    public AudioCodec AudioCodec => RageCodecMap.ToAudioCodec(Codec);

    AudioCodec IAudioEntry.Codec => AudioCodec;

    IReadOnlyList<AudioRawChunk> IAudioEntry.RawChunks => _rawChunks;

    public string CodecName => Codec switch
    {
        0x00 or 0x01 => "PCM",
        0x02 => "Convolution IR (0x02)",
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

    public bool IsSupported => Codec == RageConstants.OpusCodecId;
}

/// <summary>
/// Multichannel music AWC container (standalone file or slice inside an RPF9 archive).
/// </summary>
public sealed class AwcFile
{
    public const byte MusicFlags = 0x25;
    public const int MaxAwcHeader = 4 << 20;

    /// <summary>Tags whose payloads are kept as raw data on the file / streams.</summary>
    public static readonly byte[] KeptRawChunkTags = [0x36, 0xB2, 0x5C];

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

    /// <summary>All <c>0xBD</c> markers in table order, with their resolved known names.</summary>
    public List<AwcMarker> Markers { get; } = [];

    /// <summary>Paired region markers (start sample, end sample) in 48 kHz frames.</summary>
    public List<(uint StartSample, uint EndSample)> Regions { get; } = [];

    /// <summary>The flag-driven header parse, when it succeeded (null means the heuristic scan ran).</summary>
    public AwcHeader? Header { get; private set; }

    /// <summary>File-level chunk map: first occurrence of every tag across the streams.</summary>
    public IReadOnlyDictionary<byte, AwcChunk> ChunkMap => _chunkMap;

    internal readonly Dictionary<byte, AwcChunk> _chunkMap = [];

    /// <summary>Raw payloads of the kept non-audio chunks, attributed at file level.</summary>
    public List<AwcRawChunk> FileRawChunks { get; } = [];

    /// <summary>File-level peak from the first kept 0x36 chunk, or null when absent.</summary>
    public uint? FilePeak
    {
        get
        {
            foreach (var chunk in FileRawChunks)
            {
                if (chunk.Type == 0x36 && chunk.Data.Length >= 4)
                {
                    return BinaryPrimitives.ReadUInt32LittleEndian(chunk.Data);
                }
            }

            return null;
        }
    }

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

        // Flag-driven parse first; the heuristic scan is only a fallback (logged).
        Dictionary<byte, (int Offset, int Size)>? chunks = null;
        if (AwcHeader.TryParse(head, out var parsed) && parsed is not null)
        {
            var merged = MergeStreamChunks(parsed, infoOff);
            if (merged.TryGetValue(0x48, out var fmtChunk) && merged.TryGetValue(0x55, out var dataChunk)
                && TryValidateFormatChunk(f, fmtChunk, dataChunk, parsed))
            {
                chunks = merged;
                Header = parsed;
            }
            else
            {
                AwcLog.Info($"{Name}: flag-driven header parse did not yield a consistent 0x48/0x55 chunk map; using the heuristic scan");
            }
        }

        if (chunks is null)
        {
            AwcLog.Info($"{Name}: heuristic chunk scan in use (no flag-driven chunk map)");
            chunks = HeuristicChunkScan(head, flags, count, infoOff);
        }

        if (chunks is null)
        {
            throw new AwcError("AWC is not a multichannel music container.");
        }

        foreach (var (tag, chunk) in chunks)
        {
            _chunkMap[tag] = new AwcChunk(tag, chunk.Offset, chunk.Size);
        }

        ReadFormatChunk(f, chunks[0x48], Header);
        ReadStreamChunks(f, Header);
        ReadRawChunks(f);

        var dataRange = chunks[0x55];
        DataOffset = dataRange.Offset;
        DataSize = Math.Min(dataRange.Size, Math.Max(0, Size - DataOffset));

        NumberOfBlocks = (int)((DataSize + BlockSize - 1) / BlockSize);
        IsTruncated = DataSize < dataRange.Size;

        Estimate(f);
        if (chunks.TryGetValue(0xBD, out var cueChunk))
        {
            ReadMarkers(f, cueChunk.Offset, cueChunk.Size);
        }
    }

    /// <summary>Merges the per-stream chunk lists of a parsed header into a file-level map.</summary>
    private Dictionary<byte, (int Offset, int Size)> MergeStreamChunks(AwcHeader header, int infoOff)
    {
        var merged = new Dictionary<byte, (int, int)>();
        long limit = Size + 0x10000000L;
        for (int k = 0; k < header.Streams.Length; k++)
        {
            foreach (var chunk in header.Streams[k])
            {
                if (chunk.Offset < infoOff || chunk.Offset >= limit || chunk.Size < 0)
                {
                    continue;
                }

                merged.TryAdd(chunk.Type, (chunk.Offset, chunk.Size));
            }
        }

        return merged;
    }

    /// <summary>
    /// Reads the 0x48 chunk and validates its entries structurally. Real music headers attribute
    /// the shared chunk table to stream 0 and carry id-only words (<c>id=0 | chunk_count</c>), so
    /// the header's stream count and ids cannot cross-check the 0x48 entries (verified against the
    /// live archive, plan 7b) — sanity-check the entries themselves instead.
    /// </summary>
    private bool TryValidateFormatChunk(Stream f, (int Offset, int Size) fmtChunk, (int Offset, int Size) dataChunk, AwcHeader header)
    {
        if (fmtChunk.Size < 12 || dataChunk.Offset < 0)
        {
            return false;
        }

        var fmt = new byte[Math.Min(fmtChunk.Size, 12 + 16 * 64)];
        f.Seek(BaseOffset + fmtChunk.Offset, SeekOrigin.Begin);
        if (ReadExact(f, fmt) < 12)
        {
            return false;
        }

        int nch = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(8, 4));
        if (nch <= 0 || nch > 65535)
        {
            return false;
        }

        // Every entry must name a sane sample rate and codec; entry ids may repeat the header's
        // ids when the header carries real ones (banks), and are 0-only on music containers.
        uint mask = Joaat.StreamIdMask;
        var headerIds = header.StreamIdWords.Select(w => w & mask).Where(id => id != 0).ToHashSet();
        for (int c = 0; c < nch && 12 + 16 * c + 16 <= fmt.Length; c++)
        {
            var entry = fmt.AsSpan(12 + 16 * c, 16);
            ushort sps = BinaryPrimitives.ReadUInt16LittleEndian(entry[10..12]);
            byte codec = entry[12];
            if (sps < 4000 || codec > RageConstants.OpusCodecId)
            {
                return false;
            }

            uint sid = BinaryPrimitives.ReadUInt32LittleEndian(entry) & mask;
            if (headerIds.Count > 0 && !headerIds.Contains(sid))
            {
                return false;
            }
        }

        return true;
    }

    private Dictionary<byte, (int Offset, int Size)>? HeuristicChunkScan(byte[] head, ushort flags, uint count, int infoOff)
    {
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
                return candidate;
            }
        }

        return null;
    }

    private void ReadFormatChunk(Stream f, (int Offset, int Size) fmtChunk, AwcHeader? header)
    {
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
        // Long-form containers (menu music, score stems) carry hundreds of sub-streams.
        if (nch <= 0 || nch > 65535 || BlockSize <= 0 || BlockSize > (8 << 20) || fmt.Length < 12 + 16 * nch)
        {
            throw new AwcError("Invalid AWC stream count or block size.");
        }

        for (int c = 0; c < nch; c++)
        {
            var entry = fmt.AsSpan(12 + 16 * c, 16);
            uint sid = BinaryPrimitives.ReadUInt32LittleEndian(entry[0..4]);
            uint samples = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..8]);
            short headroom = BinaryPrimitives.ReadInt16LittleEndian(entry[8..10]);
            ushort sps = BinaryPrimitives.ReadUInt16LittleEndian(entry[10..12]);
            byte codec = entry[12];
            byte channels = entry[13];
            ushort sentinel = BinaryPrimitives.ReadUInt16LittleEndian(entry[14..16]);
            var st = new AwcStream(c, sid, sps, codec)
            {
                HeaderSamples = samples,
                Headroom = headroom,
            };
            if (header is not null && c < header.Streams.Length)
            {
                st._chunks.AddRange(header.Streams[c]);
            }

            // Entry channels (0x0D): 1 mono / 2 stereo. The 0xFFFF sentinel (0x0E) marks the entry
            // end; anything else is logged and ignored.
            if (sentinel != 0xFFFF)
            {
                AwcLog.Info($"{Name}: stream {c} 0x48 entry sentinel is 0x{sentinel:X4} (expected 0xFFFF)");
            }

            if (channels is 1 or 2)
            {
                st.OpusChannels = channels;
                st.DeclaredChannels = channels;
            }

            Streams.Add(st);
        }
    }

    /// <summary>
    /// Reads the per-stream chunks the flag-driven header attributed: the typed <c>0x76</c>
    /// format info, the <c>0xA3</c> seek table, and the raw payloads of 0x36 / 0xB2 / 0x5C.
    /// Music framing attributes the shared chunk table to stream 0 (verified against the live
    /// archive), so its file-level chunks reach every sub-stream instead.
    /// </summary>
    private void ReadStreamChunks(Stream f, AwcHeader? header)
    {
        if (header is null)
        {
            return; // heuristic mode has no per-stream attribution
        }

        if (header.MusicFraming)
        {
            var shared = header.Streams.SelectMany(s => s)
                .Where(c => c.Type is not 0x48 and not 0x55)
                .ToList();
            if (shared.Count == 0)
            {
                return;
            }

            foreach (var st in Streams)
            {
                ApplyStreamChunks(f, st, shared);
            }

            return;
        }

        for (int c = 0; c < Streams.Count && c < header.Streams.Length; c++)
        {
            ApplyStreamChunks(f, Streams[c], header.Streams[c]);
        }
    }

    private void ApplyStreamChunks(Stream f, AwcStream st, IReadOnlyList<AwcChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            switch (chunk.Type)
            {
                case 0x76:
                    if (chunk.Size is >= 20 and <= 0x100 && chunk.Offset + chunk.Size <= Size)
                    {
                        var data = new byte[chunk.Size];
                        f.Seek(BaseOffset + chunk.Offset, SeekOrigin.Begin);
                        if (ReadExact(f, data) == chunk.Size)
                        {
                            var format = AwcFormatInfo.Parse(data);
                            st.Format = format;
                            if (format.Channels is 1 or 2 && st.DeclaredChannels == 0)
                            {
                                st.OpusChannels = format.Channels;
                                st.DeclaredChannels = format.Channels;
                            }
                        }
                    }

                    break;
                case 0xA3:
                    if (chunk.Size is >= 4 and <= 0x100000 && chunk.Offset + chunk.Size <= Size)
                    {
                        var data = new byte[chunk.Size];
                        f.Seek(BaseOffset + chunk.Offset, SeekOrigin.Begin);
                        if (ReadExact(f, data) == chunk.Size)
                        {
                            st.SeekTableChunk = AwcChunkData.ParseSeekTable(data);
                        }
                    }

                    break;
                default:
                    if (Array.IndexOf(KeptRawChunkTags, chunk.Type) >= 0
                        && chunk.Size is > 0 and <= (1 << 20) && chunk.Offset + chunk.Size <= Size)
                    {
                        var data = new byte[chunk.Size];
                        f.Seek(BaseOffset + chunk.Offset, SeekOrigin.Begin);
                        if (ReadExact(f, data) == chunk.Size)
                        {
                            st._rawChunks.Add(new AwcRawChunk(chunk.Type, data));
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>File-level raw payloads (also used when no per-stream attribution exists).</summary>
    private void ReadRawChunks(Stream f)
    {
        foreach (var (tag, chunk) in _chunkMap)
        {
            if (Array.IndexOf(KeptRawChunkTags, tag) < 0
                || chunk.Size is <= 0 or > (1 << 20)
                || chunk.Offset + chunk.Size > Size)
            {
                continue;
            }

            var data = new byte[chunk.Size];
            f.Seek(BaseOffset + chunk.Offset, SeekOrigin.Begin);
            if (ReadExact(f, data) == chunk.Size)
            {
                FileRawChunks.Add(new AwcRawChunk(tag, data));
            }
        }
    }

    private void ReadMarkers(Stream f, int offset, int size)
    {
        if (size < 16 || size > 0x100000 || offset + size > Size)
        {
            return;
        }

        var buf = new byte[size];
        f.Seek(BaseOffset + offset, SeekOrigin.Begin);
        int got = ReadExact(f, buf);
        var (markers, regions, cues, trackId) = AwcMarkerTable.Parse(buf.AsSpan(0, got));
        Markers.AddRange(markers);
        Regions.AddRange(regions);
        Cues.AddRange(cues);
        TrackId = trackId;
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
                // Channels come from the 0x48 header (0x0D) or the stream's 0x76 (0x1D); the first
                // packet's TOC stereo bit is only the fallback for streams without a declared count.
                if (st.DeclaredChannels == 0 && ents[c] > 0 && pos + 3 <= blkLen)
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
        if (writers.Count == 0)
        {
            return;
        }

        int nch = Streams.Count;
        var states = new AwcSubStreamState[nch];
        // Worst case: a full block of minimum-size Opus packets (a record is at least 3 bytes).
        int subBlockCount = (BlockSize + AwcBlockReader.SubBlockSize - 1) / AwcBlockReader.SubBlockSize;
        var packets = new AwcPacketRef[subBlockCount * 700 + 64];
        using var f = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var blk = new byte[BlockSize];
        var counts = new int[nch];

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

                counts[c] = e;
                entSum += e;
            }

            if (corrupt)
            {
                break;
            }

            int pos = AwcBlockReader.DataStart(nch, counts);
            for (int c = 0; c < nch; c++)
            {
                if (writers.TryGetValue(c, out var writer))
                {
                    EmitSubStreamBlock(blk, got, c, counts[c], pos, writer, states, packets);
                }

                pos += counts[c] * 0x800;
            }

            progress?.Invoke((b + 1) / (double)NumberOfBlocks);
        }
    }

    /// <summary>
    /// Parses one sub-stream's 2 KiB sub-blocks out of an already-read block, applies the shared
    /// budget/overlap rules and writes the kept packets to its writer.
    /// </summary>
    private void EmitSubStreamBlock(
        byte[] blk,
        int got,
        int c,
        int subBlockCount,
        int subStreamDataStart,
        OggOpusWriter writer,
        AwcSubStreamState[] states,
        AwcPacketRef[] packets)
    {
        var st = Streams[c];
        var state = states[c] ??= new AwcSubStreamState();
        int parsed = 0;
        for (int e = 0; e < subBlockCount; e++)
        {
            int entStart = subStreamDataStart + e * 0x800;
            if (entStart >= got)
            {
                break;
            }

            int entLen = Math.Min(0x800, got - entStart);
            parsed += AwcBlockReader.ParseSubBlockPackets(blk.AsSpan(), entStart, entLen, packets.AsSpan(parsed, packets.Length - parsed));
            if (parsed >= packets.Length)
            {
                break;
            }
        }

        if (parsed == 0)
        {
            return;
        }

        int channels = Math.Max(1, st.OpusChannels);
        var header = AwcSubStreamHeader.Read(blk.AsSpan(0, 0x18 * Streams.Count), c);
        var (first, end, shortfall) = AwcBlockReader.TrimBlockPackets(
            blk.AsSpan(), packets.AsSpan(0, parsed), header.BlockSamples, header.SkipSamples, channels, state);

        for (int i = first; i < end; i++)
        {
            writer.Add(blk.AsSpan(packets[i].Offset, packets[i].Length));
        }

        for (int i = first; i < end; i++)
        {
            state.EmittedFrames += packets[i].Frames;
        }

        state.SetTail(blk.AsSpan(), packets.AsSpan(0, end), end);
        state.PrevShortfall = shortfall;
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
            var writer = new OggOpusWriter(outPath, (uint)(0x4157 + idx), st.SampleRate, stTags, gain,
                preSkip: AwcConstants.OpusPreSkip + PlayBeginPreSkip(st));
            writer.FinalGranule = DeclaredFinalGranule(st, AwcConstants.OpusPreSkip + PlayBeginPreSkip(st));
            writers[idx] = writer;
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

    /// <summary>
    /// The declared end of a stream as an absolute Ogg granule (pre-skip + declared sample count,
    /// plan section 4), or null when the container declares no length. The 0x76 play range trims
    /// the output where present.
    /// </summary>
    internal static long? DeclaredFinalGranule(AwcStream st, int preSkip)
    {
        long frames = st.HeaderSamples > 0 ? st.HeaderSamples / (uint)Math.Max(1, st.OpusChannels) : 0;
        if (st.PlayEnd > 0)
        {
            frames = frames > 0 ? Math.Min(frames, st.PlayEnd) : st.PlayEnd;
        }

        // Ogg Opus granules always count 48 kHz samples, whatever rate the container declares.
        return frames > 0 ? preSkip + ToOpusGranules(frames, st.SampleRate) : null;
    }

    /// <summary>The 0x76 play-begin offset as extra Opus pre-skip (48 kHz samples).</summary>
    internal static int PlayBeginPreSkip(AwcStream st) => (int)ToOpusGranules(st.PlayBegin, st.SampleRate);

    private static long ToOpusGranules(long frames, int sampleRate) =>
        sampleRate is > 0 and not 48000 ? (long)Math.Round(frames * 48000.0 / sampleRate) : frames;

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
        using var writer = new OggOpusWriter(outputPath, 0x4157, first.SampleRate, outputGain: gain)
        {
            FinalGranule = DeclaredFinalGranule(first, AwcConstants.OpusPreSkip),
        };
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
