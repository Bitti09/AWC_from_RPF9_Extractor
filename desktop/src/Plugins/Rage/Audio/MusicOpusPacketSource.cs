using System.Buffers.Binary;
using Awc.Core;
using Awc.Core.Audio;
using Awc.Plugin.Rage.Containers;
using Awc.Plugin.Rage.Audio;
using Awc.Audio;

namespace Awc.Plugin.Rage.Audio;

/// <summary>
/// Reads the raw Opus packets of one sub-stream of a multichannel <see cref="AwcFile"/> (standalone
/// or sliced inside an RPF9 archive) with zero temporary files.
/// <para>
/// Construction performs only a header-and-seek-table pass (<c>24*n + 4*sum(counts)</c> bytes per
/// block, ~0.05% of block payload) plus block 0, then parses subsequent blocks lazily as playback
/// or seeking reaches them — falling back to eager parsing if any seek table is non-monotonic.
/// </para>
/// </summary>
public sealed class MusicOpusPacketSource : IAwcOpusPacketSource
{
    private readonly record struct PacketSlice(long FileOffset, ushort Length, long SampleStart, int FrameSamples);

    private readonly record struct BlockMeta(
        long BlockFileOffset,
        int ToRead,
        int SubStreamOffset,
        int SubBlockCount,
        uint SkipSamples,
        uint BlockSamples,
        uint[] RawSeekOffsets);

    private readonly FileStream _stream;
    private readonly List<PacketSlice> _packets = [];
    private readonly List<OpusPacketInfo> _index = [];
    private readonly List<long> _gridStarts = [];
    private readonly List<int> _gridFirstPacket = [];
    private readonly List<BlockMeta> _blocks = [];
    private readonly AwcSubStreamState _state = new();
    private readonly AwcPacketRef[] _scratchPackets;
    private readonly byte[] _scratchBlock;
    private readonly uint _declaredFrames;
    private int _nextBlock;
    private long _sampleCursor;
    private bool _seekTableBad;

    /// <summary>Raw seek-table entries read from the container (continuous timeline, one per 2 KiB sub-block).</summary>
    public IReadOnlyList<uint> SeekTable { get; } = [];

    /// <summary>Number of blocks parsed so far (diagnostics / lazy-loading tests).</summary>
    public int ParsedBlockCount => _nextBlock;

    /// <summary>Total number of blocks discovered in the container header pass.</summary>
    public int TotalBlockCount => _blocks.Count;

    public int SourceChannels { get; }
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;

    /// <summary>
    /// The frames discarded in front of the decode. The encoder's run-in (1920+ samples on streamed music)
    /// is added here when detected, so playback and seeking start on the track (SparkIV's <c>TrimStreamedOpus</c>).
    /// </summary>
    public int PreSkipSamples { get; private set; } = AudioPipelineConfig.StandardOpusPreSkip;
    public short OutputGainQ78 { get; }

    public int PacketCount
    {
        get
        {
            EnsureAllBlocks();
            return _packets.Count;
        }
    }

    public long TotalPcmFrames { get; private set; }

    public MusicOpusPacketSource(AwcFile awc, int streamIndex, bool applyHeadroom = true, bool eager = false)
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
        int hdrLen = 0x18 * nch;
        var hdrBuf = new byte[hdrLen];
        var counts = new int[nch];
        int maxSubBlocks = (awc.BlockSize + AwcBlockReader.SubBlockSize - 1) / AwcBlockReader.SubBlockSize;
        _scratchPackets = new AwcPacketRef[maxSubBlocks * 700 + 64];
        _scratchBlock = new byte[awc.BlockSize];

        var seek = new List<uint>();
        long prevRawSeek = -1;

        // 1. Header-only pass: read 24*n + 4*sum(counts) bytes per block without touching packet payloads.
        for (int b = 0; b < awc.NumberOfBlocks; b++)
        {
            long off = awc.DataOffset + (long)b * awc.BlockSize;
            int toRead = (int)Math.Min(awc.BlockSize, awc.DataOffset + awc.DataSize - off);
            if (toRead < hdrLen) break;

            long blockFileOffset = awc.BaseOffset + off;
            _stream.Seek(blockFileOffset, SeekOrigin.Begin);
            if (ReadExact(_stream, hdrBuf) < hdrLen) break;

            int entSum = 0;
            bool corrupt = false;
            for (int c = 0; c < nch; c++)
            {
                int e = BinaryPrimitives.ReadInt32LittleEndian(hdrBuf.AsSpan(0x18 * c + 4, 4));
                if (e < 0 || e > 4096)
                {
                    corrupt = true;
                    break;
                }
                counts[c] = e;
                entSum += e;
            }
            if (corrupt) break;

            int subCount = counts[streamIndex];
            int seekBytes = 4 * entSum;
            var seekBuf = seekBytes > 0 ? new byte[seekBytes] : [];
            if (seekBytes > 0 && ReadExact(_stream, seekBuf) < seekBytes) break;

            int mySeekBase = 0;
            for (int c = 0; c < streamIndex; c++) mySeekBase += counts[c];

            var blockSeek = new uint[subCount];
            for (int sb = 0; sb < subCount; sb++)
            {
                uint sPos = BinaryPrimitives.ReadUInt32LittleEndian(seekBuf.AsSpan((mySeekBase + sb) * 4, 4));
                blockSeek[sb] = sPos;
                seek.Add(sPos);
                if (sPos < prevRawSeek) _seekTableBad = true;
                prevRawSeek = sPos;
            }

            int pos = ((hdrLen + 4 * entSum) + 0x7FF) & ~0x7FF;
            for (int c = 0; c < streamIndex; c++) pos += counts[c] * AwcBlockReader.SubBlockSize;

            uint skipSamples = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.AsSpan(0x18 * streamIndex + 8, 4));
            uint blockSamples = BinaryPrimitives.ReadUInt32LittleEndian(hdrBuf.AsSpan(0x18 * streamIndex + 12, 4));

            _blocks.Add(new BlockMeta(blockFileOffset, toRead, pos, subCount, skipSamples, blockSamples, blockSeek));
        }

        SeekTable = seek.ToArray();
        _declaredFrames = st.HeaderSamples > 0 ? st.HeaderSamples / (uint)Math.Max(1, st.OpusChannels) : 0;

        if (eager || _seekTableBad || _declaredFrames == 0)
        {
            EnsureAllBlocks();
        }
        else if (_blocks.Count > 0)
        {
            ParseNextBlock();
            TotalPcmFrames = _blocks.Count == 1
                ? Math.Max(0, _sampleCursor - PreSkipSamples)
                : _declaredFrames;
        }
    }

    public bool HasPacket(int packetIndex)
    {
        if (packetIndex < 0) return false;
        while (_packets.Count <= packetIndex && _nextBlock < _blocks.Count)
        {
            ParseNextBlock();
        }

        return packetIndex < _packets.Count;
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex)
    {
        if (!HasPacket(packetIndex))
        {
            throw new ArgumentOutOfRangeException(nameof(packetIndex));
        }

        return _index[packetIndex];
    }

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        if (!HasPacket(packetIndex))
        {
            throw new ArgumentOutOfRangeException(nameof(packetIndex));
        }

        var p = _packets[packetIndex];
        _stream.Seek(p.FileOffset, SeekOrigin.Begin);
        return ReadExact(_stream, destination[..p.Length]);
    }

    /// <summary>
    /// Sample-exact packet lookup: parses only up to the block containing <paramref name="targetPcmFrame"/>,
    /// then uses the emitted sub-block position grid to binary-search a single sub-block.
    /// </summary>
    public int FindPacketIndexForFrame(long targetPcmFrame)
    {
        long target = targetPcmFrame + PreSkipSamples;
        while (_nextBlock < _blocks.Count && _sampleCursor <= target)
        {
            ParseNextBlock();
        }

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

    private void EnsureAllBlocks()
    {
        while (_nextBlock < _blocks.Count)
        {
            ParseNextBlock();
        }
    }

    private void ParseNextBlock()
    {
        if (_nextBlock >= _blocks.Count) return;
        var meta = _blocks[_nextBlock++];

        int payloadLen = meta.ToRead - meta.SubStreamOffset;
        if (payloadLen > 0 && meta.SubBlockCount > 0)
        {
            _stream.Seek(meta.BlockFileOffset + meta.SubStreamOffset, SeekOrigin.Begin);
            int readLen = Math.Min(payloadLen, meta.SubBlockCount * AwcBlockReader.SubBlockSize);
            int got = ReadExact(_stream, _scratchBlock.AsSpan(meta.SubStreamOffset, readLen));
            int availEnd = meta.SubStreamOffset + got;

            int parsed = 0;
            for (int e = 0; e < meta.SubBlockCount; e++)
            {
                int entStart = meta.SubStreamOffset + e * AwcBlockReader.SubBlockSize;
                if (entStart >= availEnd) break;
                int entLen = Math.Min(AwcBlockReader.SubBlockSize, availEnd - entStart);
                parsed += AwcBlockReader.ParseSubBlockPackets(
                    _scratchBlock.AsSpan(0, availEnd),
                    entStart,
                    entLen,
                    _scratchPackets.AsSpan(parsed, _scratchPackets.Length - parsed));
                if (parsed >= _scratchPackets.Length) break;
            }

            if (parsed > 0)
            {
                var (start, end, shortfall) = AwcBlockReader.TrimBlockPackets(
                    _scratchBlock.AsSpan(0, availEnd),
                    _scratchPackets.AsSpan(0, parsed),
                    meta.BlockSamples,
                    meta.SkipSamples,
                    SourceChannels,
                    _state);

                int lastSubBlock = -1;
                for (int i = start; i < end; i++)
                {
                    var p = _scratchPackets[i];
                    int subBlock = (p.Offset - meta.SubStreamOffset) / AwcBlockReader.SubBlockSize;
                    if (!_seekTableBad && subBlock != lastSubBlock && subBlock < meta.RawSeekOffsets.Length)
                    {
                        lastSubBlock = subBlock;
                        _gridStarts.Add(_sampleCursor);
                        _gridFirstPacket.Add(_packets.Count);
                    }

                    _packets.Add(new PacketSlice(meta.BlockFileOffset + p.Offset, (ushort)p.Length, _sampleCursor, p.Frames));
                    _index.Add(new OpusPacketInfo(_sampleCursor, p.Frames));
                    _sampleCursor += p.Frames;
                }

                _state.SetTail(_scratchBlock.AsSpan(0, availEnd), _scratchPackets.AsSpan(0, end), end);
                _state.PrevShortfall = shortfall;
            }
        }

        if (_nextBlock == _blocks.Count)
        {
            long decoded = Math.Max(0, _sampleCursor - AudioPipelineConfig.StandardOpusPreSkip);
            long extra = _declaredFrames > 0 ? decoded - _declaredFrames : 0;
            if (extra is >= 1920 and <= 60000)
            {
                PreSkipSamples = AudioPipelineConfig.StandardOpusPreSkip + (int)extra;
            }

            TotalPcmFrames = Math.Max(0, _sampleCursor - PreSkipSamples);
        }
    }

    private static int ReadExact(Stream s, Span<byte> buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf[total..]);
            if (n == 0) break;
            total += n;
        }

        return total;
    }

    public void Dispose() => _stream.Dispose();
}
