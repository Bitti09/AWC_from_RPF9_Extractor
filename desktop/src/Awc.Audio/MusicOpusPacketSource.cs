using System.Buffers.Binary;
using Awc.Core;
using Awc.Core.Containers;

namespace Awc.Audio;

/// <summary>
/// Reads the raw Opus packets of one sub-stream of a multichannel <see cref="AwcFile"/> (standalone
/// or sliced inside an RPF9 archive) with zero temporary files. The shared
/// <see cref="AwcBlockReader"/> applies each block's <c>block_samples / channels</c> frame budget
/// and removes the packets that overlap into the next block (<c>skip_samples</c>), so duplicated
/// boundary packets never reach the decoder and the stream runs exactly its declared length.
/// The per-sub-stream seek tables of the container describe one sample position per 2 KiB
/// sub-block; they are parsed and validated per block, and the equivalent emitted-position grid
/// bounds <see cref="FindPacketIndexForFrame"/> to a single sub-block — sample-exact seeking
/// without scanning packets.
/// </summary>
public sealed class MusicOpusPacketSource : IAwcOpusPacketSource
{
    private readonly record struct PacketSlice(long FileOffset, ushort Length, long SampleStart, int FrameSamples);

    private readonly FileStream _stream;
    private readonly List<PacketSlice> _packets = [];

    /// <summary>Emitted sample position where each indexed sub-block's first kept packet starts.</summary>
    private readonly List<long> _gridStarts = [];

    /// <summary>Packet index at which each indexed sub-block begins.</summary>
    private readonly List<int> _gridFirstPacket = [];

    /// <summary>Raw seek-table entries read from the container (continuous timeline, one per 2 KiB sub-block).</summary>
    public IReadOnlyList<uint> SeekTable { get; } = [];

    private readonly OpusPacketInfo[] _index;

    public int SourceChannels { get; }
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    /// <summary>
    /// The frames discarded in front of the decode. The encoder's run-in (the streamed music's, 1920 samples or
    /// more, whose last 20 ms repeat the track's end) is added here, so playback and seeking start on the track
    /// (SparkIV's <c>TrimStreamedOpus</c>).
    /// </summary>
    public int PreSkipSamples { get; private set; } = AudioPipelineConfig.StandardOpusPreSkip;
    public short OutputGainQ78 { get; }
    public int PacketCount => _packets.Count;
    public long TotalPcmFrames { get; private set; }

    public MusicOpusPacketSource(AwcFile awc, int streamIndex, bool applyHeadroom = true)
    {
        if (streamIndex < 0 || streamIndex >= awc.Streams.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(streamIndex));
        }

        var st = awc.Streams[streamIndex];
        if (!st.IsSupported)
        {
            throw new AwcError($"Unsupported codec: {st.CodecName}");
        }

        SourceChannels = Math.Clamp(st.OpusChannels, 1, 2);
        OutputGainQ78 = applyHeadroom ? OggOpusWriter.HeadroomToOpusGain(st.Headroom) : (short)0;
        _stream = new FileStream(awc.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        int nch = awc.Streams.Count;
        var blk = new byte[awc.BlockSize];
        var counts = new int[nch];
        int subBlockCount = (awc.BlockSize + AwcBlockReader.SubBlockSize - 1) / AwcBlockReader.SubBlockSize;
        var packets = new AwcPacketRef[subBlockCount * 700 + 64];
        var seekTables = new uint[subBlockCount];
        var state = new AwcSubStreamState();
        var seek = new List<uint>();
        long sampleCursor = 0;
        bool seekTableBad = false;

        for (int b = 0; b < awc.NumberOfBlocks; b++)
        {
            long off = awc.DataOffset + (long)b * awc.BlockSize;
            int toRead = (int)Math.Min(awc.BlockSize, awc.DataOffset + awc.DataSize - off);
            long blockFileOffset = awc.BaseOffset + off;
            _stream.Seek(blockFileOffset, SeekOrigin.Begin);
            int got = ReadExact(_stream, blk.AsSpan(0, toRead));
            if (got < 0x18 * nch)
            {
                break;
            }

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
            }

            if (corrupt)
            {
                break;
            }

            int dataStart = AwcBlockReader.DataStart(nch, counts);
            int subStreamDataStart = dataStart;
            for (int c = 0; c < streamIndex; c++)
            {
                subStreamDataStart += counts[c] * 0x800;
            }

            int parsed = 0;
            for (int e = 0; e < counts[streamIndex]; e++)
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

            var header = AwcSubStreamHeader.Read(blk.AsSpan(0, 0x18 * nch), streamIndex);
            if (counts[streamIndex] > 0)
            {
                var table = AwcBlockReader.ReadSeekTable(
                    blk.AsSpan(), AwcBlockReader.SeekTableOffset(streamIndex, counts), counts[streamIndex]);
                for (int i = 1; i < table.Length && !seekTableBad; i++)
                {
                    if (table[i] < table[i - 1])
                    {
                        seekTableBad = true;
                        AwcLog.Info($"{awc.Name}: sub-stream {streamIndex} seek table is not monotonic (block {b}); ignoring it");
                    }
                }

                if (!seekTableBad)
                {
                    seek.AddRange(table);
                }
            }

            if (parsed == 0)
            {
                continue;
            }

            var (first, end, shortfall) = AwcBlockReader.TrimBlockPackets(
                blk.AsSpan(), packets.AsSpan(0, parsed), header.BlockSamples, header.SkipSamples, SourceChannels, state);

            int gridSubBlock = -1;
            for (int i = first; i < end; i++)
            {
                int subBlock = (packets[i].Offset - subStreamDataStart) / 0x800;
                if (subBlock != gridSubBlock)
                {
                    gridSubBlock = subBlock;
                    _gridStarts.Add(sampleCursor);
                    _gridFirstPacket.Add(_packets.Count);
                }

                var p = packets[i];
                _packets.Add(new PacketSlice(blockFileOffset + p.Offset, (ushort)p.Length, sampleCursor, p.Frames));
                sampleCursor += p.Frames;
            }

            state.SetTail(blk.AsSpan(), packets.AsSpan(0, end), end);
            state.PrevShortfall = shortfall;
        }

        SeekTable = seek.ToArray();
        _index = new OpusPacketInfo[_packets.Count];
        for (int i = 0; i < _packets.Count; i++)
        {
            _index[i] = new OpusPacketInfo(_packets[i].SampleStart, _packets[i].FrameSamples);
        }

        // Streamed music carries the encoder's run-in in front (SparkIV's TrimStreamedOpus): when the decode is
        // that much longer than the stream's declared sample count, the run-in is skipped like the Opus pre-skip.
        long declared = st.HeaderSamples > 0 ? st.HeaderSamples / (uint)Math.Max(1, st.OpusChannels) : 0;
        long decoded = Math.Max(0, sampleCursor - AudioPipelineConfig.StandardOpusPreSkip);
        long extra = declared > 0 ? decoded - declared : 0;
        if (extra is >= 1920 and <= 60000)
        {
            PreSkipSamples = AudioPipelineConfig.StandardOpusPreSkip + (int)extra;
        }

        TotalPcmFrames = Math.Max(0, sampleCursor - PreSkipSamples);
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex) => _index[packetIndex];

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        var p = _packets[packetIndex];
        _stream.Seek(p.FileOffset, SeekOrigin.Begin);
        return ReadExact(_stream, destination[..p.Length]);
    }

    /// <summary>
    /// Sample-exact packet lookup: the sub-block position grid (the seek tables' emitted timeline)
    /// bounds the search to one sub-block, then the packets inside it are binary-searched.
    /// </summary>
    public int FindPacketIndexForFrame(long targetPcmFrame)
    {
        long target = targetPcmFrame + PreSkipSamples;
        if (_gridFirstPacket.Count > 0)
        {
            int lo = 0, hi = _gridStarts.Count - 1;
            int sb = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (_gridStarts[mid] <= target)
                {
                    sb = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            if (sb >= 0)
            {
                int from = _gridFirstPacket[sb];
                int to = (sb + 1 < _gridFirstPacket.Count ? _gridFirstPacket[sb + 1] : _packets.Count) - 1;
                if (to >= from)
                {
                    return PacketIndexSearch.FindRange(_index, from, to, target);
                }
            }
        }

        return PacketIndexSearch.Find(_index, target);
    }

    private static int ReadExact(Stream s, Span<byte> buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf[total..]);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    public void Dispose() => _stream.Dispose();
}
