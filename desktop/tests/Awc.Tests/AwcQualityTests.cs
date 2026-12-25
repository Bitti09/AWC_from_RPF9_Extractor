using System.Buffers.Binary;
using Awc.Audio;
using Awc.Plugin.Rage.Containers;
using Xunit;
using Awc.Core.Audio;

namespace Awc.Tests;

/// <summary>Quality tests (plan section 4 / 7.2): Ogg final-granule trimming, float WAV default,
/// ReplayGain tags from the container's own fields.</summary>
public sealed class AwcQualityTests
{
    private const byte Toc20Stereo = 0x0C; // 20 ms stereo packet = 960 frames

    private static byte[] Pkt(byte fill) => [Toc20Stereo, fill, 1, 2, 3, 4, 5, 6, 7];

    /// <summary>All Ogg page granule positions of a file, last one first flag as EOS.</summary>
    private static List<(long Granule, bool Eos)> ReadOggPages(string path)
    {
        var pages = new List<(long, bool)>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hdr = new byte[27];
        var segTable = new byte[255];
        while (AwcFileReader.ReadExact(fs, hdr) == 27 && hdr.AsSpan(0, 4).SequenceEqual("OggS"u8))
        {
            int segCount = hdr[26];
            if (AwcFileReader.ReadExact(fs, segTable.AsSpan(0, segCount)) < segCount) break;
            int body = 0;
            for (int i = 0; i < segCount; i++) body += segTable[i];
            if (AwcFileReader.ReadExact(fs, new byte[body]) < body) break;
            long granule = BinaryPrimitives.ReadInt64LittleEndian(hdr.AsSpan(6, 8));
            pages.Add((granule, (hdr[5] & 0x04) != 0));
        }

        return pages;
    }

    private sealed class AwcFileReader
    {
        public static int ReadExact(Stream s, Span<byte> buf)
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
    }

    [Fact]
    public void OggOpusWriter_FinalGranule_TrimsTheCrossingPacket()
    {
        // Four 960-frame packets = 3840 granule; the declared length is 1920 frames (+312 pre-skip).
        string path = Path.Combine(Path.GetTempPath(), $"awc_ogg_{Guid.NewGuid():N}.opus");
        try
        {
            using (var w = new OggOpusWriter(path, 1))
            {
                w.FinalGranule = Awc.Core.AwcConstants.OpusPreSkip + 1920;
                for (int i = 0; i < 4; i++) w.Add(Pkt((byte)(i + 1)));
            }

            var pages = ReadOggPages(path);
            Assert.True(pages.Count >= 2);
            Assert.True(pages[^1].Eos);
            Assert.Equal(Awc.Core.AwcConstants.OpusPreSkip + 1920, pages[^1].Granule);
            // No page granule exceeds the declared end (monotonic, trimmed).
            Assert.All(pages, p => Assert.True(p.Granule <= Awc.Core.AwcConstants.OpusPreSkip + 1920));
            Assert.Equal((Awc.Core.AwcConstants.OpusPreSkip + 1920) / 48000.0, OggSeconds(path), 5);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void OggOpusWriter_WithoutFinalGranule_KeepsTheAccumulatedGranule()
    {
        string path = Path.Combine(Path.GetTempPath(), $"awc_ogg_{Guid.NewGuid():N}.opus");
        try
        {
            using (var w = new OggOpusWriter(path, 1))
            {
                for (int i = 0; i < 3; i++) w.Add(Pkt((byte)(i + 1)));
            }

            var pages = ReadOggPages(path);
            Assert.Equal(3 * 960L, pages[^1].Granule);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AwcFile_Extract_EndsAtTheDeclaredSampleCount()
    {
        // Build the two-block music fixture from the reader tests: the stream declares 2×1920
        // frames while the blocks carry duplicated overlap packets; the Ogg must end at the
        // declared length, not at the raw packet total.
        var p1 = Pkt(1);
        var p2 = Pkt(2);
        var b0 = BuildBlock([SubBlock(p1, p2, Pkt(3))], skipSamples: 0);
        var b1 = BuildBlock([SubBlock(p2, Pkt(4), Pkt(5))], skipSamples: 1920);

        string path = WriteMusicFixture([b0, b1], declaredFrames: 2 * 1920);
        string outPath = path + ".opus";
        try
        {
            var awc = new AwcFile(path);
            awc.Extract(new Dictionary<int, string> { [0] = outPath });

            var pages = ReadOggPages(outPath);
            long expected = Awc.Core.AwcConstants.OpusPreSkip + 2 * 1920;
            Assert.True(pages[^1].Eos);
            Assert.Equal(expected, pages[^1].Granule);
            Assert.All(pages, p => Assert.True(p.Granule <= expected));
        }
        finally
        {
            File.Delete(path);
            File.Delete(outPath);
        }
    }

    [Fact]
    public void WavWriter_Float32_DefaultWritesIeeeFloat()
    {
        var packets = new List<byte[]> { Pkt(1), Pkt(2), Pkt(3) };
        using var src = new InMemoryOpusPacketSource(packets, sourceChannels: 2);
        using var prov = new AwcOpusDataProvider(src, ownsSource: false);
        string path = Path.Combine(Path.GetTempPath(), $"awc_wav_{Guid.NewGuid():N}.wav");
        try
        {
            WavWriter.WriteFloat32(prov, path);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal("RIFF"u8, bytes.AsSpan(0, 4).ToArray());
            Assert.Equal((short)3, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(20, 2))); // IEEE float
            Assert.Equal((short)32, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(34, 2))); // 32 bit
            // Duration matches the provider's length exactly (3 packets × 960 frames, pre-skip 0).
            int dataAt = bytes.AsSpan().IndexOf("data"u8);
            uint dataBytes = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(dataAt + 4, 4));
            Assert.Equal((ulong)(3 * 960L) * 8, dataBytes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AwcLoudness_GainFromHeadroom_PeakFromChunks()
    {
        var st = new AwcStream(0, 1, 48000, 0x0B) { Headroom = -320 };
        Assert.Equal("+3.20 dB", AwcLoudness.ReplayGainTrackGain(st.Headroom));
        Assert.Null(AwcLoudness.ReplayGainTrackGain(0));
        Assert.Equal("-1.50 dB", AwcLoudness.ReplayGainTrackGain(150));

        // 0x76 peak (24-byte form) with the float amplitude 0.5.
        var peakBytes = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(peakBytes.AsSpan(0x14), BitConverter.SingleToUInt32Bits(0.5f));
        var format = AwcFormatInfo.Parse(peakBytes);
        st.Format = format;
        Assert.Equal("0.5", AwcLoudness.ReplayGainTrackPeak(st));

        // 0x36 peak chunk when the format form carries no peak.
        st.Format = AwcFormatInfo.Parse(new byte[32]);
        var peakData = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(peakData, BitConverter.SingleToUInt32Bits(0.25f));
        st.AddRawChunk(new AwcRawChunk(0x36, peakData));
        Assert.Equal("0.25", AwcLoudness.ReplayGainTrackPeak(st));

        // Unsane bit patterns are treated as "no peak".
        st.AddRawChunk(new AwcRawChunk(0x36, [0xFF, 0xFF, 0xFF, 0xFF]));
        Assert.Equal("0.25", AwcLoudness.ReplayGainTrackPeak(st)); // first chunk wins
    }

    // ------------------------------------------------------------------ fixture helpers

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

    private static byte[] BuildBlock(byte[][] subBlocks, uint skipSamples)
    {
        // One sub-stream, one sub-block: header (24 bytes) + seek table (4) + pad to 0x800 + data.
        var blk = new byte[0x1000];
        BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(0), 0xFFFFFFFF);
        BinaryPrimitives.WriteInt32LittleEndian(blk.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(8), skipSamples);
        BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(12), 2 * 960 * 2); // budget: 1920 frames
        BinaryPrimitives.WriteUInt32LittleEndian(blk.AsSpan(24), 0);           // seek table
        subBlocks[0].AsSpan().CopyTo(blk.AsSpan(0x800));
        return blk;
    }

    private static string WriteMusicFixture(byte[][] blocks, long declaredFrames)
    {
        int n = 1;
        var fmt48 = new byte[12 + 16 * n];
        BinaryPrimitives.WriteUInt32LittleEndian(fmt48, (uint)blocks.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt48.AsSpan(4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt48.AsSpan(8), (uint)n);
        var e = fmt48.AsSpan(12, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(e, 0x010CD333);
        BinaryPrimitives.WriteUInt32LittleEndian(e[4..], (uint)(declaredFrames * 2));
        BinaryPrimitives.WriteInt16LittleEndian(e[8..], (short)0);
        BinaryPrimitives.WriteUInt16LittleEndian(e[10..], 48000);
        e[12] = 0x0B;
        e[13] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(e[14..], 0xFFFF);

        int dataLen = blocks.Sum(b => b.Length);
        int headSize = 0x10 + 2 * n + 4 * (n + 1) + 4 * n + 8 * 2; // tables + id + two tags
        int dataOff = headSize + fmt48.Length;
        var head = new byte[headSize];
        "ADAT"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), 0x0025);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), (uint)n);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)headSize);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(0x10), 0);  // first chunk index
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x12), 0);  // offset table
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x1A), 0x010CD333 | (2u << 29));
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x1E), (0x48UL << 56) | ((ulong)fmt48.Length << 28) | (uint)(headSize));
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x26), (0x55UL << 56) | ((ulong)dataLen << 28) | (uint)dataOff);

        var all = new byte[dataOff + dataLen];
        head.CopyTo(all, 0);
        fmt48.CopyTo(all, headSize);
        int w = dataOff;
        foreach (var b in blocks)
        {
            b.CopyTo(all, w);
            w += b.Length;
        }

        string path = Path.Combine(Path.GetTempPath(), $"awc_quality_{Guid.NewGuid():N}.awc");
        File.WriteAllBytes(path, all);
        return path;
    }

    private static double OggSeconds(string path)
    {
        var pages = ReadOggPages(path);
        return pages[^1].Granule / 48000.0;
    }
}
