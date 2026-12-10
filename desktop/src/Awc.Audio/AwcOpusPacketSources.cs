using System.Buffers.Binary;
using Awc.Core.Containers;

namespace Awc.Audio;

/// <summary>
/// In-memory Opus packet source (useful for speech clips, synthetic streams, and unit tests).
/// </summary>
public sealed class InMemoryOpusPacketSource : IAwcOpusPacketSource
{
    private readonly List<byte[]> _packets;
    private readonly OpusPacketInfo[] _index;

    public int SourceChannels { get; }
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public int PreSkipSamples { get; }
    public short OutputGainQ78 { get; }
    public int PacketCount => _packets.Count;
    public long TotalPcmFrames { get; }

    public InMemoryOpusPacketSource(
        IEnumerable<byte[]> packets,
        int sourceChannels = 2,
        int preSkipSamples = 0,
        short outputGainQ78 = 0)
    {
        SourceChannels = Math.Clamp(sourceChannels, 1, 2);
        PreSkipSamples = Math.Max(0, preSkipSamples);
        OutputGainQ78 = outputGainQ78;
        _packets = [.. packets];
        _index = new OpusPacketInfo[_packets.Count];

        long cursor = 0;
        for (int i = 0; i < _packets.Count; i++)
        {
            int frames = OggOpusWriter.OpusPacketSamples(_packets[i]);
            _index[i] = new OpusPacketInfo(cursor, frames);
            cursor += frames;
        }

        TotalPcmFrames = Math.Max(0, cursor - PreSkipSamples);
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex) => _index[packetIndex];

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        var pkt = _packets[packetIndex];
        pkt.AsSpan().CopyTo(destination);
        return pkt.Length;
    }

    public int FindPacketIndexForFrame(long targetPcmFrame) =>
        PacketIndexSearch.Find(_index, targetPcmFrame + PreSkipSamples);

    public void Dispose() { }
}

/// <summary>
/// Reads raw Opus packets directly from a multichannel <see cref="AwcFile"/> (standalone or sliced inside an RPF9 archive)
/// without writing any temporary files to disk.
/// </summary>
public sealed class AwcStreamOpusPacketSource : IAwcOpusPacketSource
{
    private readonly record struct PacketSlice(long FileOffset, ushort Length, long SampleStart, int FrameSamples);

    private readonly FileStream _stream;
    private readonly List<PacketSlice> _packets = [];

    public int SourceChannels { get; }
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public int PreSkipSamples => AudioPipelineConfig.StandardOpusPreSkip;
    public short OutputGainQ78 { get; }
    public int PacketCount => _packets.Count;
    public long TotalPcmFrames { get; }

    public AwcStreamOpusPacketSource(AwcFile awc, int streamIndex, bool applyHeadroom = true)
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
        var ents = new int[nch];
        long sampleCursor = 0;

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
                if (c == streamIndex)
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

                            int frames = OggOpusWriter.OpusPacketSamples(ent.Slice(p + 2, n));
                            _packets.Add(new PacketSlice(blockFileOffset + entStart + p + 2, n, sampleCursor, frames));
                            sampleCursor += frames;
                            p += 2 + n;
                        }
                    }
                    break;
                }

                pos += ents[c] * 0x800;
            }
        }

        TotalPcmFrames = Math.Max(0, sampleCursor - PreSkipSamples);
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex)
    {
        var p = _packets[packetIndex];
        return new OpusPacketInfo(p.SampleStart, p.FrameSamples);
    }

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        var p = _packets[packetIndex];
        _stream.Seek(p.FileOffset, SeekOrigin.Begin);
        return ReadExact(_stream, destination[..p.Length]);
    }

    public int FindPacketIndexForFrame(long targetPcmFrame)
    {
        long target = targetPcmFrame + PreSkipSamples;
        int lo = 0;
        int hi = _packets.Count - 1;
        int best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_packets[mid].SampleStart <= target)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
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

/// <summary>
/// Reads raw Opus packets directly from an Ogg Opus byte stream (such as a slice inside a
/// <c>.radiopak</c>, <c>.podpak</c>, or <c>.scorepak</c> file, or a standalone <c>.opus</c> file).
/// </summary>
public sealed class OggOpusPacketSource : IAwcOpusPacketSource
{
    private readonly List<byte[]> _packets = [];
    private readonly OpusPacketInfo[] _index;

    public int SourceChannels { get; } = 2;
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public int PreSkipSamples { get; }
    public short OutputGainQ78 { get; }
    public int PacketCount => _packets.Count;
    public long TotalPcmFrames { get; }

    public OggOpusPacketSource(Stream oggStream, long? length = null)
    {
        long startPos = oggStream.Position;
        long endPos = length.HasValue ? startPos + length.Value : oggStream.Length;

        var pending = new MemoryStream();
        var headerBuf = new byte[27];
        var segTable = new byte[255];
        int packetOrdinal = 0;

        while (oggStream.Position + 27 <= endPos)
        {
            if (ReadExact(oggStream, headerBuf) < 27)
            {
                break;
            }

            if (!headerBuf.AsSpan(0, 4).SequenceEqual("OggS"u8))
            {
                break;
            }

            int segCount = headerBuf[26];
            if (oggStream.Position + segCount > endPos)
            {
                break;
            }

            if (ReadExact(oggStream, segTable.AsSpan(0, segCount)) < segCount)
            {
                break;
            }

            int bodyBytes = 0;
            for (int i = 0; i < segCount; i++)
            {
                bodyBytes += segTable[i];
            }

            if (oggStream.Position + bodyBytes > endPos)
            {
                break;
            }

            var body = new byte[bodyBytes];
            if (ReadExact(oggStream, body) < bodyBytes)
            {
                break;
            }

            int cursor = 0;
            for (int i = 0; i < segCount; i++)
            {
                int lacing = segTable[i];
                if (lacing > 0)
                {
                    pending.Write(body, cursor, lacing);
                    cursor += lacing;
                }

                if (lacing < 255)
                {
                    var packet = pending.ToArray();
                    pending.SetLength(0);
                    if (packetOrdinal == 0 && packet.Length >= 19 && packet.AsSpan(0, 8).SequenceEqual("OpusHead"u8))
                    {
                        SourceChannels = Math.Clamp((int)packet[9], 1, 2);
                        PreSkipSamples = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(10, 2));
                        OutputGainQ78 = BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(16, 2));
                    }
                    else if (packetOrdinal == 1 && packet.Length >= 8 && packet.AsSpan(0, 8).SequenceEqual("OpusTags"u8))
                    {
                        // Metadata header packet — skip for audio decoding.
                    }
                    else if (packet.Length > 0)
                    {
                        _packets.Add(packet);
                    }
                    packetOrdinal++;
                }
            }
        }

        _index = new OpusPacketInfo[_packets.Count];
        long sampleCursor = 0;
        for (int i = 0; i < _packets.Count; i++)
        {
            int frames = OggOpusWriter.OpusPacketSamples(_packets[i]);
            _index[i] = new OpusPacketInfo(sampleCursor, frames);
            sampleCursor += frames;
        }

        TotalPcmFrames = Math.Max(0, sampleCursor - PreSkipSamples);
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex) => _index[packetIndex];

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        var pkt = _packets[packetIndex];
        pkt.AsSpan().CopyTo(destination);
        return pkt.Length;
    }

    public int FindPacketIndexForFrame(long targetPcmFrame) =>
        PacketIndexSearch.Find(_index, targetPcmFrame + PreSkipSamples);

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

    public void Dispose() { }
}

/// <summary>
/// Reads raw 2048-byte-framed (<c>UNIT = 0x800</c>) Opus bank streams used by Interactive Score clips
/// (<c>score.json</c> <c>parts[].clips[]</c>), matching <c>extractor/awc_score.py::_write_stream</c>.
/// Each 2048-byte unit contains packed <c>&lt;uint16 len&gt; + &lt;opus packet&gt;</c> records until <c>len == 0</c>.
/// </summary>
public sealed class RawBankOpusPacketSource : IAwcOpusPacketSource
{
    public const int UnitSize = 0x800;

    private readonly byte[] _data;
    private readonly OpusPacketInfo[] _index;
    private readonly int[] _offsets;
    private readonly int[] _lengths;

    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public int SourceChannels { get; }
    public short OutputGainQ78 { get; }
    public int PreSkipSamples => 312;
    public int PacketCount => _index.Length;
    public long TotalPcmFrames { get; }

    public RawBankOpusPacketSource(string archivePath, long position, long size, int channels = 2, short headroom = 0, bool applyHeadroom = true)
    {
        if (size <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), "Raw bank stream size must be positive.");
        }

        SourceChannels = Math.Clamp(channels, 1, 2);
        OutputGainQ78 = applyHeadroom ? OggOpusWriter.HeadroomToOpusGain(headroom) : (short)0;

        _data = new byte[size];
        using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            fs.Seek(position, SeekOrigin.Begin);
            int total = 0;
            while (total < _data.Length)
            {
                int n = fs.Read(_data, total, _data.Length - total);
                if (n == 0) break;
                total += n;
            }
        }

        var indexList = new List<OpusPacketInfo>();
        var offList = new List<int>();
        var lenList = new List<int>();
        long sampleCursor = 0;

        for (int unit = 0; unit < _data.Length; unit += UnitSize)
        {
            int unitEnd = Math.Min(unit + UnitSize, _data.Length);
            int p = unit;
            while (p + 2 <= unitEnd)
            {
                int n = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(p, 2));
                if (n == 0 || p + 2 + n > unitEnd)
                {
                    break;
                }

                int frames = OggOpusWriter.OpusPacketSamples(_data.AsSpan(p + 2, n));
                if (frames <= 0) frames = 960;
                indexList.Add(new OpusPacketInfo(sampleCursor, frames));
                offList.Add(p + 2);
                lenList.Add(n);
                sampleCursor += frames;
                p += 2 + n;
            }
        }

        _index = indexList.ToArray();
        _offsets = offList.ToArray();
        _lengths = lenList.ToArray();
        TotalPcmFrames = Math.Max(0, sampleCursor - PreSkipSamples);
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex) => _index[packetIndex];

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        int len = _lengths[packetIndex];
        _data.AsSpan(_offsets[packetIndex], len).CopyTo(destination);
        return len;
    }

    public int FindPacketIndexForFrame(long targetPcmFrame) =>
        PacketIndexSearch.Find(_index, targetPcmFrame + PreSkipSamples);

    public void WriteOggOpus(string outputPath) => WriteOggOpus(outputPath, null);

    public void WriteOggOpus(string outputPath, IReadOnlyDictionary<string, string>? tags)
    {
        using var writer = new OggOpusWriter(outputPath, 0x5343, SampleRate, tags, outputGain: OutputGainQ78);
        for (int i = 0; i < _index.Length; i++)
        {
            writer.Add(_data.AsSpan(_offsets[i], _lengths[i]).ToArray());
        }
    }

    public void Dispose() { }
}

internal static class PacketIndexSearch
{
    public static int Find(OpusPacketInfo[] index, long targetSample)
    {
        if (index.Length == 0)
        {
            return 0;
        }

        int lo = 0;
        int hi = index.Length - 1;
        int best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (index[mid].SampleStart <= targetSample)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }
}
