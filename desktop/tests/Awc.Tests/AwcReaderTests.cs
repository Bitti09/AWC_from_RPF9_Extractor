using System.Buffers.Binary;
using Awc.Audio;
using Awc.Core;
using Awc.Plugin.Rage.Containers;
using Awc.Plugin.Rage.Hashing;
using Xunit;
using Awc.Plugin.Rage.Audio;
using Awc.Plugin.Rage;

namespace Awc.Tests;

/// <summary>
/// Synthetic-fixture tests for the AWC reader (plan section 7.2): flag-driven header tables,
/// the 0x76 format forms, the budget/overlap block reader, and the 0xBD markers. No real
/// audio.rpf is needed — every container is built byte by byte.
/// </summary>
public sealed class AwcReaderTests
{
    // Opus TOC bytes: config 1 = 20 ms (960 frames), config 0 = 10 ms (480 frames);
    // bit 2 = stereo; code 0 = one frame.
    private const byte Toc20Stereo = 0x0C;
    private const byte Toc10Stereo = 0x04;

    private static byte[] Pkt(byte toc, byte fill, int payload = 7) =>
        [toc, fill, ..new byte[payload]];

    // ------------------------------------------------------------------ fixtures

    /// <summary>
    /// Builds one music block: 24-byte sub-stream headers, one seek table (u32 per 2 KiB
    /// sub-block) per sub-stream, padding to 2 KiB, then every sub-stream's sub-blocks in order.
    /// </summary>
    private static byte[] BuildBlock(
        int streamCount,
        int[] subBlockCounts,
        uint[] skipSamples,
        uint[] blockSamples,
        byte[][][] subBlocks)
    {
        long headerBytes = 24L * streamCount;
        for (int c = 0; c < streamCount; c++)
        {
            headerBytes += 4L * subBlockCounts[c];
        }

        int dataStart = (int)(((headerBytes + 0x7FF) / 0x800) * 0x800);
        int total = dataStart;
        for (int c = 0; c < streamCount; c++)
        {
            total += subBlockCounts[c] * 0x800;
        }

        var blk = new byte[total];
        int tableAt = 24 * streamCount;
        for (int c = 0; c < streamCount; c++)
        {
            int at = 24 * c;
            BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(at), 0xFFFFFFFF);      // start_entry
            BinaryPrimitives.WriteInt32LittleEndian(blk.AsSpan(at + 4), subBlockCounts[c]);
            BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(at + 8), skipSamples[c]);
            BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(at + 12), blockSamples[c]);
            // +0x10 / +0x14 stay zero
            for (int i = 0; i < subBlockCounts[c]; i++)
            {
                // One sample position per 2 KiB sub-block (monotonic dummy values).
                BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(tableAt + 4 * i), (uint)(i * 960));
            }

            tableAt += 4 * subBlockCounts[c];
        }

        int writeAt = dataStart;
        for (int c = 0; c < streamCount; c++)
        {
            for (int e = 0; e < subBlockCounts[c]; e++)
            {
                subBlocks[c][e].AsSpan().CopyTo(blk.AsSpan(writeAt));
                writeAt += 0x800;
            }
        }

        return blk;
    }

    /// <summary>Packs packets into a zero-padded 2 KiB sub-block (u16 length + packet records).</summary>
    private static byte[] SubBlock(params byte[][] packets)
    {
        var blk = new byte[0x800];
        int p = 0;
        foreach (var pkt in packets)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(blk.AsSpan(p, 2), (ushort)pkt.Length);
            pkt.CopyTo(blk, p + 2);
            p += 2 + pkt.Length;
        }

        return blk;
    }

    /// <summary>A complete music AWC container in memory.</summary>
    private sealed class MusicAwc
    {
        public ushort Version = 1;
        public ushort Flags = 0x0025;
        public bool WithHeaderTables = true;
        public uint[] StreamIds = [];
        public byte[] StreamChannels = [];
        public uint[] StreamSamples = [];
        public short[] StreamHeadroom = [];
        public byte[][] Blocks = [];                 // raw block images (one 0x55 data chunk)
        public int BlockSize = 0x2000;
        public uint BlockCount = 1;
        public List<byte[]> StreamFormats = [];      // per-stream 0x76 payloads
        public List<(byte Tag, byte[] Data)> RawChunks = []; // extra chunks in stream 0's map
        public List<byte[]> MarkerRecords = [];

        public byte[] Build()
        {
            int n = StreamIds.Length;
            var fmt48 = new byte[12 + 16 * n];
            BinaryPrimitives.WriteUInt32LittleEndian(fmt48, BlockCount);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt48.AsSpan(4), (uint)BlockSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fmt48.AsSpan(8), (uint)n);
            for (int c = 0; c < n; c++)
            {
                var e = fmt48.AsSpan(12 + 16 * c, 16);
                BinaryPrimitives.WriteUInt32LittleEndian(e, StreamIds[c]);
                BinaryPrimitives.WriteUInt32LittleEndian(e[4..], StreamSamples[c]);
                BinaryPrimitives.WriteInt16LittleEndian(e[8..], StreamHeadroom[c]);
                BinaryPrimitives.WriteUInt16LittleEndian(e[10..], 48000);
                e[12] = 0x0B;
                e[13] = StreamChannels[c];
                BinaryPrimitives.WriteUInt16LittleEndian(e[14..], 0xFFFF);
            }

            var chunks = new List<(byte Tag, byte[] Data)>();
            chunks.AddRange(StreamFormats.Select(f => ((byte)0x76, f)));
            chunks.AddRange(RawChunks);
            chunks.Add((0x48, fmt48));
            if (MarkerRecords.Count > 0)
            {
                var markers = new byte[16 * MarkerRecords.Count];
                for (int i = 0; i < MarkerRecords.Count; i++)
                {
                    MarkerRecords[i].CopyTo(markers, 16 * i);
                }

                chunks.Add((0xBD, markers));
            }

            int dataLen = Blocks.Sum(b => b.Length);
            int tagCount = chunks.Count + 1; // + the 0x55 data tag
            int headSize = 0x10;
            if (WithHeaderTables)
            {
                headSize += 2 * n + 4 * (n + 1);
            }

            headSize += 4 * n + 8 * tagCount;

            // Place the non-data chunks after the header, then the 0x55 tag, then the payloads.
            var placements = new (byte Tag, int Offset, int Size)[tagCount];
            int at = headSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                placements[i] = (chunks[i].Tag, at, chunks[i].Data.Length);
                at += chunks[i].Data.Length;
                at = (at + 7) & ~7;
            }

            placements[^1] = (0x55, at, dataLen);
            int dataOff = at;
            int total = dataOff + dataLen;

            var head = new byte[headSize];
            "ADAT"u8.CopyTo(head);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), Version);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), (uint)n);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)headSize);

            int pos = 0x10;
            if (WithHeaderTables)
            {
                // Shared tag table: stream 0 owns every tag, the rest own none beyond it.
                for (int c = 0; c < n; c++)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(pos), c == 0 ? (ushort)0 : (ushort)chunks.Count);
                    pos += 2;
                }

                for (int i = 0; i <= n; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(pos), 0); // offset table
                    pos += 4;
                }
            }

            for (int c = 0; c < n; c++)
            {
                int count = !WithHeaderTables || c == 0 ? tagCount : 0;
                BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(pos), StreamIds[c] | ((uint)count << 29));
                pos += 4;
            }

            for (int i = 0; i < tagCount; i++)
            {
                ulong tag = ((ulong)placements[i].Tag << 56)
                            | ((ulong)(uint)placements[i].Size << 28)
                            | (uint)placements[i].Offset;
                BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(pos), tag);
                pos += 8;
            }

            var body = new byte[total - headSize];
            for (int i = 0; i < chunks.Count; i++)
            {
                chunks[i].Data.CopyTo(body, placements[i].Offset - headSize);
            }

            int w = 0;
            foreach (var b in Blocks)
            {
                b.AsSpan().CopyTo(body.AsSpan(dataOff - headSize + w));
                w += b.Length;
            }

            var all = new byte[headSize + body.Length];
            head.CopyTo(all, 0);
            body.CopyTo(all, headSize);
            return all;
        }
    }

    private static string WriteTemp(byte[] data)
    {
        string path = Path.Combine(Path.GetTempPath(), $"awc_fixture_{Guid.NewGuid():N}.awc");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static byte[] BuildFormatChunk(uint samples, byte codec, byte channels)
    {
        var d = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(d, samples);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), 48000);
        d[0x1C] = codec;
        d[0x1D] = channels;
        return d;
    }

    private static MusicAwc OneStreamFixture(byte[][] blocks, uint samples, int blockCount, byte[]? format = null)
    {
        return new MusicAwc
        {
            StreamIds = [0x010CD333],
            StreamChannels = [2],
            StreamSamples = [samples],
            StreamHeadroom = [0],
            Blocks = blocks,
            BlockCount = (uint)blockCount,
            StreamFormats = format is null ? [] : [format],
        };
    }

    // ------------------------------------------------------------------ header flag tables

    [Fact]
    public void AwcHeader_ParsesAllFourFlagLayouts()
    {
        // 0xFF61: extra u32 word + first-chunk index + offset table (0x40|0x20|0x01).
        var head = new byte[0x3C];
        "ADAT"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4), 0xFF610001);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)head.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x10), 0x00C0FFEE); // extra word
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(0x14), 0); // stream 0 starts at tag 0
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(0x16), 1); // stream 1 starts at tag 1
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x18), 11); // offset table (n+1 entries)
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x1C), 22);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x20), 33);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x24), 0x00000005 | (1u << 29)); // id | 1 chunk
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x28), 0x00000007 | (1u << 29));
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x2C), (0x76UL << 56) | (32UL << 28) | 0x100UL);
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x34), (0x55UL << 56) | (16UL << 28) | 0x200UL);

        Assert.True(AwcHeader.TryParse(head, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal((ushort)0xFF61, parsed!.Flags);
        Assert.Equal(0x00C0FFEEu, parsed.ExtraWord);
        Assert.False(parsed.MusicFraming);
        Assert.Equal(new ushort[] { 0, 1 }, parsed.FirstChunkIndex);
        Assert.Equal(new uint[] { 11, 22, 33 }, parsed.OffsetTable);
        Assert.Equal(5u, parsed.StreamId(0));
        Assert.Equal(7u, parsed.StreamId(1));
        Assert.Equal(0x76, Assert.Single(parsed.Streams[0]).Type);
        Assert.Equal(0x55, Assert.Single(parsed.Streams[1]).Type);

        // 0xFF21 / 0xFF25: no extra word, but first-chunk index + offset table.
        foreach (ushort flags in new ushort[] { 0xFF21, 0xFF25 })
        {
            var head2 = new byte[0x26];
            "ADAT"u8.CopyTo(head2);
            BinaryPrimitives.WriteUInt32LittleEndian(head2.AsSpan(4), (uint)((flags << 16) | 1));
            BinaryPrimitives.WriteUInt32LittleEndian(head2.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(head2.AsSpan(12), (uint)head2.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(head2.AsSpan(0x10), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(head2.AsSpan(0x12), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(head2.AsSpan(0x16), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(head2.AsSpan(0x1A), 0x00000009);
            BinaryPrimitives.WriteUInt64LittleEndian(head2.AsSpan(0x1E), (0x48UL << 56) | (44UL << 28) | 0x80UL);

            Assert.True(AwcHeader.TryParse(head2, out var parsed2));
            Assert.NotNull(parsed2);
            Assert.Equal(flags, parsed2!.Flags);
            Assert.Null(parsed2.ExtraWord);
            Assert.Equal(0x48, Assert.Single(parsed2.Streams[0]).Type);
            Assert.Equal(flags == 0xFF25, parsed2.MusicFraming);
        }

        // 0xFF02 (speech): no optional tables, sequential per-stream tags from the id words.
        var head3 = new byte[0x1C];
        "ADAT"u8.CopyTo(head3);
        BinaryPrimitives.WriteUInt32LittleEndian(head3.AsSpan(4), 0xFF020001);
        BinaryPrimitives.WriteUInt32LittleEndian(head3.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(head3.AsSpan(12), (uint)head3.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(head3.AsSpan(0x10), (1u << 29) | 0x1234);
        BinaryPrimitives.WriteUInt64LittleEndian(head3.AsSpan(0x14), (0x76UL << 56) | (20UL << 28) | 0x20UL);

        Assert.True(AwcHeader.TryParse(head3, out var parsed3));
        Assert.NotNull(parsed3);
        Assert.Equal(0x1234u, parsed3!.StreamId(0));
        Assert.Equal(1, parsed3.ChunkCount(0));
        Assert.Equal(0x76, parsed3.Streams[0][0].Type);
    }

    [Fact]
    public void AwcHeader_RejectsInconsistentLayouts()
    {
        var head = new byte[0x20];
        "ADAT"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4), 0xFF020001);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)head.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x10), (5u << 29) | 0x1234); // 5 tags, room for 1

        Assert.False(AwcHeader.TryParse(head, out var parsed));
        Assert.Null(parsed);
    }

    // ------------------------------------------------------------------ 0x76 format forms

    [Fact]
    public void AwcFormatInfo_ThirtyTwoByteForm_ReadsCodecAt0x1CNot0x13()
    {
        var d = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(d, 240000);            // samples
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), 96000);   // loop point
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), 32000);   // rate
        BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(10), -320);    // headroom
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(12), 240000); // samples2 (NOT loopBegin/loopEnd)
        d[0x13] = 0xFF;                                                 // NOT the codec in this form
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0x16), 7011); // repeated loop start (0xFFFF = none)
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0x1A), 1234); // first peak
        d[0x1C] = 0x05;                                                 // XMA2
        d[0x1D] = 0x01;                                                 // mono
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(0x1E), 0);

        var f = AwcFormatInfo.Parse(d);
        Assert.Equal(32, f.Size);
        Assert.Equal(240000u, f.SampleCount);
        Assert.Equal(96000u, f.LoopPoint);
        Assert.Equal((ushort)32000, f.SampleRate);
        Assert.Equal((short)-320, f.Headroom);
        Assert.Equal(240000u, f.Samples2);
        Assert.Equal((ushort)7011, f.LoopStartShort);
        Assert.Equal((ushort)1234, f.FirstPeak);
        Assert.Equal((ushort)0, f.LoopBegin);
        Assert.Equal((ushort)0, f.LoopEnd);
        Assert.Equal((ushort)0, f.PlayEnd);
        Assert.Equal(0, f.PlayBegin);
        Assert.Equal(0x05, f.Codec);
        Assert.Equal(1, f.Channels);
        Assert.Null(f.Peak);
        Assert.True(f.HasCodecByte);
    }

    [Fact]
    public void AwcFormatInfo_TwentyAndTwentyFourByteForms()
    {
        var d24 = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(d24, 96000);
        BinaryPrimitives.WriteUInt16LittleEndian(d24.AsSpan(8), 48000);
        BinaryPrimitives.WriteInt16LittleEndian(d24.AsSpan(10), -120);
        BinaryPrimitives.WriteUInt32LittleEndian(d24.AsSpan(0x14), 0x00C0D0E0); // peak

        var f24 = AwcFormatInfo.Parse(d24);
        Assert.Equal(24, f24.Size);
        Assert.Equal(RageConstants.OpusCodecId, f24.Codec); // 0x13 == 0 means Opus
        Assert.Equal(0x00C0D0E0u, f24.Peak);
        Assert.Equal(0, f24.Channels);

        var d20 = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(d20, 48000);
        d20[0x13] = 0x02; // non-zero passes through as the codec id

        var f20 = AwcFormatInfo.Parse(d20);
        Assert.Equal(20, f20.Size);
        Assert.Equal(0x02, f20.Codec);
        Assert.Null(f20.Peak);
    }

    [Fact]
    public void AwcFile_UsesDeclaredChannelCount_AndKeepsRawAndSeekChunks()
    {
        var sub = SubBlock(Pkt(Toc20Stereo, 1), Pkt(Toc20Stereo, 2), Pkt(Toc20Stereo, 3), Pkt(Toc20Stereo, 4));
        var block = BuildBlock(1, [1], [0], [4 * 960 * 2], [[sub]]);
        var peak = new byte[9];
        peak[0] = 0x36;
        var meta = new byte[5];
        meta[0] = 0xB2;

        var fixture = OneStreamFixture([block], samples: 4 * 960 * 2, blockCount: 1, format: BuildFormatChunk(4 * 960 * 2, 0x0B, 2));
        fixture.RawChunks.Add((0x36, peak));
        fixture.RawChunks.Add((0xB2, meta));

        string path = WriteTemp(fixture.Build());
        try
        {
            var awc = new AwcFile(path);
            Assert.NotNull(awc.Header); // flag-driven parse succeeded
            var st = awc.Streams[0];
            Assert.Equal(2, st.DeclaredChannels); // from the 0x48 entry byte 0x0D
            Assert.Equal(2, st.OpusChannels);
            Assert.Equal(7680u, st.HeaderSamples);

            Assert.NotNull(st.Format);
            Assert.Equal(7680u, st.Format!.SampleCount);
            Assert.Equal(0x0B, st.Format.Codec);
            Assert.Equal(2, st.Format.Channels);

            // Raw chunks kept (0x36 peak, 0xB2 metadata), per stream and at file level.
            Assert.Equal(2, st.RawChunks.Count);
            Assert.Equal(0x36, st.RawChunks[0].Type);
            Assert.Equal(0xB2, st.RawChunks[1].Type);
            Assert.Equal(2, awc.FileRawChunks.Count);

            // Full chunk map: format, raw chunks, block format, data.
            Assert.Equal(5, awc.ChunkMap.Count);
            Assert.True(awc.ChunkMap.ContainsKey(0x76));
            Assert.True(awc.ChunkMap.ContainsKey(0x36));
            Assert.True(awc.ChunkMap.ContainsKey(0xB2));
            Assert.True(awc.ChunkMap.ContainsKey(0x48));
            Assert.True(awc.ChunkMap.ContainsKey(0x55));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ------------------------------------------------------------------ budget / overlap

    [Fact]
    public void BlockReader_BudgetKeepsCrossingPacket_AndDropsLaterOnes()
    {
        // Budget 1920 frames (block_samples 3840, stereo): two 960-frame packets reach it,
        // the packets behind the budget are dropped.
        var sub = SubBlock(Pkt(Toc20Stereo, 1), Pkt(Toc20Stereo, 2), Pkt(Toc20Stereo, 3), Pkt(Toc20Stereo, 4));
        var packets = new AwcPacketRef[8];
        int n = AwcBlockReader.ParseSubBlockPackets(sub.AsSpan(), 0, sub.Length, packets);
        Assert.Equal(4, n);

        var state = new AwcSubStreamState();
        var (first, end, shortfall) = AwcBlockReader.TrimBlockPackets(
            sub.AsSpan(), packets.AsSpan(0, n), blockSamples: 3840, skipSamples: 0, channels: 2, state);
        Assert.Equal(0, first);
        Assert.Equal(2, end);
        Assert.Equal(0, shortfall);

        // A block that falls short of its budget keeps everything and reports the shortfall.
        var (first2, end2, shortfall2) = AwcBlockReader.TrimBlockPackets(
            sub.AsSpan(), packets.AsSpan(0, 1), blockSamples: 3840, skipSamples: 0, channels: 2, state);
        Assert.Equal(0, first2);
        Assert.Equal(1, end2);
        Assert.Equal(960, shortfall2);
    }

    [Fact]
    public void BlockReader_DuplicateOverlapTailRemoved_ByteMatchRequired()
    {
        var p1 = Pkt(Toc20Stereo, 1);
        var p2 = Pkt(Toc20Stereo, 2);
        var p3 = Pkt(Toc20Stereo, 3);

        // Block 0: budget 1920 keeps p1 + p2 (p2 reaches it).
        var block0 = SubBlock(p1, p2, p3);
        var refs0 = new AwcPacketRef[8];
        int n0 = AwcBlockReader.ParseSubBlockPackets(block0.AsSpan(), 0, block0.Length, refs0);
        var state = new AwcSubStreamState();
        var (f0, e0, sh0) = AwcBlockReader.TrimBlockPackets(block0.AsSpan(), refs0.AsSpan(0, n0), 3840, 0, 2, state);
        Assert.Equal(0, f0);
        Assert.Equal(2, e0);
        Assert.Equal(0, sh0);
        state.SetTail(block0.AsSpan(), refs0.AsSpan(0, e0), e0);

        // Block 1 repeats p2 (the budget-retained tail) and continues with new packets.
        var p4 = Pkt(Toc20Stereo, 4);
        var block1 = SubBlock(p2, p4, Pkt(Toc20Stereo, 5));
        var refs1 = new AwcPacketRef[8];
        int n1 = AwcBlockReader.ParseSubBlockPackets(block1.AsSpan(), 0, block1.Length, refs1);
        // skip_samples 1920 (both channels) = 960 frames = exactly p2's duration.
        var (f1, e1, sh1) = AwcBlockReader.TrimBlockPackets(block1.AsSpan(), refs1.AsSpan(0, n1), 3840, 1920, 2, state);
        Assert.Equal(1, f1); // the duplicated p2 is dropped
        Assert.Equal(2, e1); // the budget keeps p2 + p4; the third packet is behind the budget
        Assert.Equal(0, sh1);

        // A leading packet that does NOT match the previous tail byte-for-byte stays.
        var foreign = Pkt(Toc20Stereo, 0x77);
        var block2 = SubBlock(foreign, p4);
        var refs2 = new AwcPacketRef[8];
        int n2 = AwcBlockReader.ParseSubBlockPackets(block2.AsSpan(), 0, block2.Length, refs2);
        var (f2, e2, sh2) = AwcBlockReader.TrimBlockPackets(block2.AsSpan(), refs2.AsSpan(0, n2), 3840, 1920, 2, state);
        Assert.Equal(0, f2); // no byte match and no shortfall to correct with: nothing dropped
        Assert.Equal(2, e2);
    }

    [Fact]
    public void BlockReader_ShortfallCorrection_And_ZeroRemainder()
    {
        // Block 0 falls 480 frames short of its budget (1920): p1 (960) + p2 (480) = 1440.
        var p1 = Pkt(Toc20Stereo, 1);
        var p2 = Pkt(Toc10Stereo, 2); // 480 frames
        var block0 = SubBlock(p1, p2);
        var refs0 = new AwcPacketRef[8];
        int n0 = AwcBlockReader.ParseSubBlockPackets(block0.AsSpan(), 0, block0.Length, refs0);
        var state = new AwcSubStreamState();
        var (f0, e0, sh0) = AwcBlockReader.TrimBlockPackets(block0.AsSpan(), refs0.AsSpan(0, n0), 3840, 0, 2, state);
        Assert.Equal(0, f0);
        Assert.Equal(2, e0);
        Assert.Equal(480, sh0);
        state.SetTail(block0.AsSpan(), refs0.AsSpan(0, e0), e0);
        state.PrevShortfall = sh0;

        // Block 1 declares skip_samples 1920 (= 960 frames) but the previous block only played
        // 1440 frames, so the real overlap is 960 - 480 = 480 frames = exactly one 10 ms packet.
        var q1 = Pkt(Toc10Stereo, 9);   // 480 frames, foreign bytes
        var q2 = Pkt(Toc20Stereo, 10);
        var block1 = SubBlock(q1, q2);
        var refs1 = new AwcPacketRef[8];
        int n1 = AwcBlockReader.ParseSubBlockPackets(block1.AsSpan(), 0, block1.Length, refs1);
        var (f1, e1, sh1) = AwcBlockReader.TrimBlockPackets(block1.AsSpan(), refs1.AsSpan(0, n1), 3840, 1920, 2, state);
        Assert.Equal(1, f1); // q1 dropped through the shortfall correction
        Assert.Equal(2, e1);

        // A zero (or negative) remainder drops no packets.
        state.PrevShortfall = 1920;
        var (f2, e2, _) = AwcBlockReader.TrimBlockPackets(block1.AsSpan(), refs1.AsSpan(0, n1), 3840, 1920, 2, state);
        Assert.Equal(0, f2);
        Assert.Equal(2, e2);
    }

    [Fact]
    public void AwcFile_Feed_AppliesBudgetAndOverlap_EndToEnd()
    {
        // Two blocks; the second repeats the first block's budget-retained tail packet.
        var p1 = Pkt(Toc20Stereo, 1);
        var p2 = Pkt(Toc20Stereo, 2);
        var p3 = Pkt(Toc20Stereo, 3);
        var p4 = Pkt(Toc20Stereo, 4);
        var b0 = BuildBlock(1, [1], [0], [2 * 960 * 2], [[SubBlock(p1, p2, p3)]]);
        var b1 = BuildBlock(1, [1], [1920], [2 * 960 * 2], [[SubBlock(p2, p4, Pkt(Toc20Stereo, 5))]]);

        var fixture = OneStreamFixture([b0, b1], samples: 2 * 4 * 960, blockCount: 2);
        fixture.BlockSize = 0x1000;
        string path = WriteTemp(fixture.Build());
        string outPath = path + ".opus";
        try
        {
            var awc = new AwcFile(path);
            Assert.Equal(2, awc.NumberOfBlocks);
            awc.Extract(new Dictionary<int, string> { [0] = outPath });

            // The Ogg must contain exactly the kept packets: p1, p2 (block 0's budget) and p4
            // (block 1: p2 dropped as the duplicated tail, p5 behind the budget) + 2 header pages.
            var packets = ReadOggPackets(outPath);
            Assert.Equal(5, packets.Count);
            Assert.Equal(p1, packets[2]);
            Assert.Equal(p2, packets[3]);
            Assert.Equal(p4, packets[4]);
        }
        finally
        {
            File.Delete(path);
            File.Delete(outPath);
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

    private static List<byte[]> ReadOggPackets(string path)
    {
        var outp = new List<byte[]>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var pending = new MemoryStream();
        var hdr = new byte[27];
        var segTable = new byte[255];
        while (ReadExact(fs, hdr) == 27 && hdr.AsSpan(0, 4).SequenceEqual("OggS"u8))
        {
            int segCount = hdr[26];
            if (ReadExact(fs, segTable.AsSpan(0, segCount)) < segCount) break;
            int bodyBytes = 0;
            for (int i = 0; i < segCount; i++) bodyBytes += segTable[i];
            var body = new byte[bodyBytes];
            if (ReadExact(fs, body) < bodyBytes) break;
            int cursor = 0;
            for (int i = 0; i < segCount; i++)
            {
                if (segTable[i] > 0)
                {
                    pending.Write(body, cursor, segTable[i]);
                    cursor += segTable[i];
                }

                if (segTable[i] < 255)
                {
                    outp.Add(pending.ToArray());
                    pending.SetLength(0);
                }
            }
        }

        return outp;
    }

    [Fact]
    public void MusicOpusPacketSource_SeeksSampleExactly_ViaSubBlockGrid()
    {
        var p1 = Pkt(Toc20Stereo, 1);
        var p2 = Pkt(Toc20Stereo, 2);
        var p3 = Pkt(Toc20Stereo, 3);
        var b0 = BuildBlock(1, [1], [0], [2 * 960 * 2], [[SubBlock(p1, p2, p3)]]);

        var fixture = OneStreamFixture([b0], samples: 2 * 960 * 2, blockCount: 1);
        string path = WriteTemp(fixture.Build());
        try
        {
            var awc = new AwcFile(path);
            using var src = new MusicOpusPacketSource(awc, 0);
            Assert.Equal(2, src.PacketCount); // budget 1920 frames keeps two 960-frame packets
            Assert.Equal(1920 - 312, src.TotalPcmFrames);
            Assert.Equal(0, src.GetPacketInfo(0).SampleStart);
            Assert.Equal(960, src.GetPacketInfo(1).SampleStart);

            // Seek targets resolve to the right packet through the sub-block grid.
            Assert.Equal(0, src.FindPacketIndexForFrame(0));
            Assert.Equal(0, src.FindPacketIndexForFrame(647));
            Assert.Equal(1, src.FindPacketIndexForFrame(648));
            Assert.Equal(1, src.FindPacketIndexForFrame(1607));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MusicOpusPacketSource_LazyParse_MatchesEagerByteForByte()
    {
        var p1 = Pkt(Toc20Stereo, 1);
        var p2 = Pkt(Toc20Stereo, 2);
        var p3 = Pkt(Toc20Stereo, 3);
        var p4 = Pkt(Toc20Stereo, 4);
        var b0 = BuildBlock(1, [1], [0], [2 * 960 * 2], [[SubBlock(p1, p2)]]);
        var b1 = BuildBlock(1, [1], [1 * 960 * 2], [2 * 960 * 2], [[SubBlock(p2, p3, p4)]]);

        var fixture = OneStreamFixture([b0, b1], samples: 3 * 960 * 2, blockCount: 2);
        fixture.BlockSize = 0x1000;
        string path = WriteTemp(fixture.Build());
        try
        {
            var awc = new AwcFile(path);
            using var lazy = new MusicOpusPacketSource(awc, 0, applyHeadroom: true, eager: false);
            using var eager = new MusicOpusPacketSource(awc, 0, applyHeadroom: true, eager: true);

            // Construction only parses block 0 in lazy mode.
            Assert.Equal(2, lazy.TotalBlockCount);
            Assert.Equal(1, lazy.ParsedBlockCount);
            Assert.Equal(2, eager.ParsedBlockCount);
            Assert.Equal(eager.SeekTable, lazy.SeekTable);

            // Reading/seeking advances lazy blocks and yields identical packets.
            Assert.True(lazy.HasPacket(0));
            Assert.Equal(1, lazy.ParsedBlockCount);
            Assert.Equal(eager.PacketCount, lazy.PacketCount);
            Assert.Equal(2, lazy.ParsedBlockCount);
            Assert.Equal(eager.TotalPcmFrames, lazy.TotalPcmFrames);

            var bufA = new byte[64];
            var bufB = new byte[64];
            for (int i = 0; i < eager.PacketCount; i++)
            {
                Assert.Equal(eager.GetPacketInfo(i), lazy.GetPacketInfo(i));
                int lenA = eager.ReadPacket(i, bufA);
                int lenB = lazy.ReadPacket(i, bufB);
                Assert.Equal(lenA, lenB);
                Assert.Equal(bufA[..lenA], bufB[..lenB]);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AwcChunkData_And_OpenViStrings_InitialsFilter()
    {
        Assert.Equal("GranularGrains", AwcChunkData.TagName(0x5A));
        Assert.Equal("GranularLoops", AwcChunkData.TagName(0xD9));
        Assert.Equal("Midi", AwcChunkData.TagName(0x68));
        Assert.Equal("Gesture", AwcChunkData.TagName(0x2B));

        Assert.True(Awc.Plugin.Rage.GameData.OpenViStrings.FitsBankInitials("jason_ai_main_ac.awc", "ATTACK_01"));
        Assert.True(Awc.Plugin.Rage.GameData.OpenViStrings.FitsBankInitials("jason_ai_main_ac.awc", "CURSE_02"));
        Assert.False(Awc.Plugin.Rage.GameData.OpenViStrings.FitsBankInitials("jason_ai_main_ac.awc", "FLOW_S000AUD"));
        Assert.True(Awc.Plugin.Rage.GameData.OpenViStrings.FitsBankInitials("generic_sfx.awc", "ZEBRA"));
    }

    // ------------------------------------------------------------------ markers

    [Fact]
    public void AwcFile_ReadsAllMarkerNames_AndPairsRegions()
    {
        var p1 = Pkt(Toc20Stereo, 1);
        var b0 = BuildBlock(1, [1], [0], [2 * 960 * 2], [[SubBlock(p1)]]);

        static byte[] Rec(uint nameHash, float value, uint sample)
        {
            var r = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(r, nameHash);
            BinaryPrimitives.WriteSingleLittleEndian(r.AsSpan(4), value);
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(8), sample);
            return r;
        }

        static byte[] RecRaw(uint nameHash, uint rawValue, uint sample)
        {
            var r = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(r, nameHash);
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), rawValue); // value carried as raw bits
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(8), sample);
            return r;
        }

        var fixture = OneStreamFixture([b0], samples: 2 * 960 * 2, blockCount: 1);
        fixture.MarkerRecords =
        [
            Rec(AwcMarker.TrackIdHash, 7f, 0),                 // standalone trackid
            Rec(AwcMarker.BeatHash, 120f, 960),                // beat marker
            Rec(AwcMarker.IntroHash, 0f, 1920),
            Rec(AwcMarker.OutroHash, 0f, 96000),
            Rec(AwcMarker.DjHash, 0f, 19200),
            Rec(0x12345678, 0f, 480),                          // unknown hash, kept raw
            RecRaw(0x55AA0000, AwcMarker.RegionStartValue, 4800), // region start (value = joaat("start"))
            RecRaw(0x66BB0000, AwcMarker.RegionEndValue, 96000),  // region end (value = joaat("end"))
        ];

        string path = WriteTemp(fixture.Build());
        try
        {
            var awc = new AwcFile(path);
            Assert.Equal(8, awc.Markers.Count);
            Assert.Equal("trackid", awc.Markers[0].Name);
            Assert.Equal("beat", awc.Markers[1].Name);
            Assert.Equal("intro", awc.Markers[2].Name);
            Assert.Equal("outro", awc.Markers[3].Name);
            Assert.Equal("dj", awc.Markers[4].Name);
            Assert.Null(awc.Markers[5].Name);
            Assert.Equal(7, awc.TrackId);
            Assert.Empty(awc.Cues);

            Assert.Single(awc.Regions);
            Assert.Equal(4800u, awc.Regions[0].StartSample);
            Assert.Equal(96000u, awc.Regions[0].EndSample);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AwcFile_HeuristicFallback_StillParses_AndLogs()
    {
        var p1 = Pkt(Toc20Stereo, 1);
        var b0 = BuildBlock(1, [1], [0], [2 * 960 * 2], [[SubBlock(p1)]]);

        var fixture = OneStreamFixture([b0], samples: 2 * 960 * 2, blockCount: 1);
        fixture.Version = 2; // unknown version: the flag-driven parse declines, the scan takes over

        string path = WriteTemp(fixture.Build());
        var logged = new List<string>();
        AwcLog.Sink = logged.Add;
        try
        {
            var awc = new AwcFile(path);
            Assert.Null(awc.Header);
            Assert.Single(awc.Streams);
            Assert.Equal(0x010CD333 & Joaat.StreamIdMask, awc.Streams[0].Id);
            Assert.Equal(2, awc.Streams[0].OpusChannels);
            Assert.Contains(logged, line => line.Contains("heuristic"));
        }
        finally
        {
            AwcLog.Sink = null;
            File.Delete(path);
        }
    }
}
