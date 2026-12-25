using System.Buffers.Binary;
using System.Text;
using Awc.Core.Games;
using Awc.Plugin.Lotus;
using Awc.Plugin.Lotus.Audio;
using Awc.Plugin.Lotus.Compression;
using Awc.Plugin.Lotus.Package;
using Awc.Plugin.Lotus.Toc;
using K4os.Compression.LZ4;
using Xunit;

namespace Awc.Tests;

public sealed class LotusPluginTests
{
    private static byte[] BuildTocEntry(long offset, long timestamp, int compLen, int len, int parentIdx, string name)
    {
        var entry = new byte[LotusToc.EntrySize];
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(0, 8), offset);
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(8, 8), timestamp);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(16, 4), compLen);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(20, 4), len);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(28, 4), parentIdx);
        Encoding.UTF8.GetBytes(name).CopyTo(entry.AsSpan(32));
        return entry;
    }

    private static byte[] BuildRawAudioHeader(
        uint fileType,
        uint formatTag,
        uint sampleRate,
        byte bits,
        byte channels,
        uint avgBytes,
        ushort blockAlign,
        ushort samplesPerBlock,
        uint payloadSize)
    {
        using var ms = new MemoryStream();
        Span<byte> u32 = stackalloc byte[4];
        Span<byte> u16 = stackalloc byte[2];

        ms.Write(new byte[16]); // hash
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0); ms.Write(u32); // merged_file_count = 0
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0); ms.Write(u32); // arguments_length = 0
        BinaryPrimitives.WriteUInt32LittleEndian(u32, fileType); ms.Write(u32);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, formatTag); ms.Write(u32);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0); ms.Write(u32); // unknown1
        ms.Write(new byte[fileType == 0x87 ? 28 : 24]); // unknown2
        BinaryPrimitives.WriteUInt32LittleEndian(u32, sampleRate); ms.Write(u32);
        ms.WriteByte(bits);
        ms.WriteByte(channels);
        BinaryPrimitives.WriteUInt32LittleEndian(u32, 0); ms.Write(u32); // unknown3
        BinaryPrimitives.WriteUInt32LittleEndian(u32, avgBytes); ms.Write(u32);
        BinaryPrimitives.WriteUInt16LittleEndian(u16, blockAlign); ms.Write(u16);
        BinaryPrimitives.WriteUInt16LittleEndian(u16, samplesPerBlock); ms.Write(u16);
        ms.Write(new byte[12]); // unknown4
        BinaryPrimitives.WriteUInt32LittleEndian(u32, payloadSize); ms.Write(u32);
        return ms.ToArray();
    }

    [Fact]
    public void LotusPlugin_RegistersAndMatchesDirectoryOrHToc()
    {
        var plugin = new LotusPlugin();
        GameRegistry.Register(plugin);

        Assert.Equal("lotus", plugin.GameId);
        Assert.True(plugin.HasCapability(GameCapabilities.DirectorySource));
        Assert.True(plugin.HasCapability(GameCapabilities.ResurrectDeleted));
        Assert.False(plugin.HasCapability(GameCapabilities.LiveRadio));
        Assert.True(plugin.CanOpen("Cache.Windows/H.Misc.toc"));
        Assert.False(plugin.CanOpen("Cache.Windows/F.Misc.toc"));
        Assert.False(plugin.CanOpen("audio.rpf"));
    }

    [Fact]
    public void LotusToc_ParsesHierarchyAndDeletedToggle()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lotus_toc_{Guid.NewGuid():N}.toc");
        try
        {
            using (var ms = new MemoryStream())
            {
                ms.Write(new byte[8]); // 8-byte header
                ms.Write(BuildTocEntry(-1, 100, 0, 0, 0, "Lotus"));
                ms.Write(BuildTocEntry(64, 200, 10, 10, 1, "Sound.wav"));
                ms.Write(BuildTocEntry(80, 0, 5, 5, 1, "Old.wav"));
                File.WriteAllBytes(tmp, ms.ToArray());
            }

            var tocDefault = new LotusToc(tmp);
            tocDefault.Read(includeDeleted: false);
            Assert.Single(tocDefault.Files);
            Assert.NotNull(tocDefault.GetFileNode("/lotus/sound.wav"));
            Assert.Null(tocDefault.GetFileNode("/lotus/old.deleted.wav"));

            var tocResurrect = new LotusToc(tmp);
            tocResurrect.Read(includeDeleted: true);
            Assert.Equal(2, tocResurrect.Files.Count);
            Assert.NotNull(tocResurrect.GetFileNode("/Lotus/Old.deleted.wav"));

            var stats = tocDefault.GetStatistics();
            Assert.Equal(2, stats.DirectoryCount); // root + Lotus
            Assert.Equal(1, stats.FileCount);
            Assert.Equal(10, stats.TotalDecompressedSize);
            Assert.Equal(1, stats.UncompressedCount);
            Assert.Equal(1, stats.SizeDistribution.Under1Kb);
            Assert.Equal("Sound.wav", tocDefault.GetLargestFile()?.Name);
            Assert.Equal(3, tocDefault.TotalEntries());
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void PreEnsmalleningCustomLz_DecodesLiteralsMatchesAndOverlap()
    {
        // 1) Literal 3 bytes: codeword = 2 (len 3) + "abc"
        // 2) Overlap match: codeword = (2 << 5) | 0x00 => matchLen = 2+2 = 4, dist = 0 (repeat 'c')
        // Total output: "abccccc" (7 bytes)
        byte[] comp = [2, (byte)'a', (byte)'b', (byte)'c', (2 << 5), 0x00];
        var dst = new byte[7];
        PreEnsmalleningDecompressor.DecompressCustomLz(comp, dst);
        Assert.Equal("abccccc", Encoding.ASCII.GetString(dst));
    }

    [Fact]
    public void Lz4BlockDecompressor_RoundTripsSizePrependedPayload()
    {
        byte[] plain = Encoding.UTF8.GetBytes("Warframe Warframe Warframe Warframe Lotus Cache!");
        var encoded = new byte[LZ4Codec.MaximumOutputSize(plain.Length)];
        int encLen = LZ4Codec.Encode(plain, encoded);

        var framed = new byte[4 + encLen];
        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), plain.Length);
        encoded.AsSpan(0, encLen).CopyTo(framed.AsSpan(4));

        var output = new byte[plain.Length];
        int decoded = Lz4BlockDecompressor.DecompressSizePrepended(framed, output);
        Assert.Equal(plain.Length, decoded);
        Assert.Equal(plain, output);
    }

    [Fact]
    public void PostEnsmallening_ParsesBigEndianBlockHeader()
    {
        Span<byte> hdr = stackalloc byte[8];
        uint comp = 1234;
        uint decomp = 4096;
        BinaryPrimitives.WriteUInt32BigEndian(hdr[0..4], 0x80000000u | (comp << 2));
        BinaryPrimitives.WriteUInt32BigEndian(hdr[4..8], (decomp << 5) | 0x1u);

        Assert.True(PostEnsmalleningDecompressor.TryParseBlockLengths(hdr, out int c, out int d));
        Assert.Equal(1234, c);
        Assert.Equal(4096, d);
    }

    [Fact]
    public void LotusAudioHeader_HandlesKindsAndXwmaPromotion()
    {
        byte[] h135 = BuildRawAudioHeader(0x87, 0x01, 48000, 16, 2, 16000, 1487, 0, 1024);
        var parsed135 = LotusAudioHeader.Parse("/Lotus/Sounds/Music.wav", h135);
        Assert.Equal(LotusAudioFormat.Xwma, parsed135.Format);
        Assert.Equal(AudioCodec.Xwma, parsed135.Codec);
        Assert.Equal("Lotus/Sounds", parsed135.GroupPath);

        byte[] h139 = BuildRawAudioHeader(0x8B, 0x05, 44100, 4, 2, 22100, 512, 500, 2048);
        var parsed139 = LotusAudioHeader.Parse("/Lotus/Sounds/Fx.wav", h139);
        Assert.Equal(LotusAudioFormat.Adpcm, parsed139.Format);
        Assert.Equal(AudioCodec.MsAdpcm, parsed139.Codec);
        Assert.Equal(500, parsed139.StreamFormat.SamplesPerBlock);
    }

    [Fact]
    public void LotusArchive_AssemblesPayloadInExactFormatOrder()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lotus_pkg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            byte[] fData = [10, 20, 30, 40];
            byte[] bData = [1, 2, 3, 4];

            static void WritePair(string dir, char prefix, byte[] cacheBytes, string nodeName)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{prefix}.Test.cache"), cacheBytes);
                using var ms = new MemoryStream();
                ms.Write(new byte[8]);
                ms.Write(BuildTocEntry(-1, 100, 0, 0, 0, "Lotus"));
                ms.Write(BuildTocEntry(0, 100, cacheBytes.Length, cacheBytes.Length, 1, nodeName));
                File.WriteAllBytes(Path.Combine(dir, $"{prefix}.Test.toc"), ms.ToArray());
            }

            WritePair(tmp, 'F', fData, "clip.wav");
            WritePair(tmp, 'B', bData, "clip.wav");

            byte[] pcmHdr = BuildRawAudioHeader(0x8B, 0x01, 48000, 16, 2, 192000, 4, 0, 6);
            WritePair(tmp, 'H', pcmHdr, "clip.wav");

            using var archive = new LotusArchive(tmp);
            var handles = archive.EnumerateAudio().ToList();
            Assert.Single(handles);
            using var pcmStream = archive.OpenAudio(handles[0]);
            var pcmOut = new byte[pcmStream.Length];
            pcmStream.ReadExactly(pcmOut);
            // PCM takes B + F => [1,2,3,4,10,20,30,40], last 6 bytes => [3,4,10,20,30,40]
            Assert.Equal([3, 4, 10, 20, 30, 40], pcmOut);

            // Opus takes F + B => [10,20,30,40,1,2,3,4], first 6 bytes => [10,20,30,40,1,2]
            using var pkg = new LotusPackage(tmp, "Test");
            pkg.ReadAllTocs();
            var opusHeader = LotusAudioHeader.Parse("/Lotus/clip.wav", BuildRawAudioHeader(0x8B, 0x07, 48000, 16, 2, 16000, 80, 0, 6));
            byte[] opusOut = LotusArchive.AssemblePayload(pkg, pkg.H!.GetFileNode("/Lotus/clip.wav")!, opusHeader);
            Assert.Equal([10, 20, 30, 40, 1, 2], opusOut);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void LotusPackageCollection_HandlesLocalizationSuffixes()
    {
        Assert.True(LotusPackageCollection.IsLocalizedPackage("Misc_en"));
        Assert.False(LotusPackageCollection.IsLocalizedPackage("Misc"));
        Assert.Equal("Misc", LotusPackageCollection.GetBasePackageName("Misc_de"));
    }

    [Fact]
    public void LotusOpusPacketSource_IndexesFixedBlockAlignChunks()
    {
        // Two 3-byte packets with valid stereo 20ms TOC byte (0xFC)
        byte[] payload = [0xFC, 0x01, 0x02, 0xFC, 0x03, 0x04];
        using var src = new LotusOpusPacketSource(payload, 2, 48000, 3);
        Assert.Equal(2, src.PacketCount);
        Assert.True(src.TotalPcmFrames > 0);
        var buf = new byte[8];
        Assert.Equal(3, src.ReadPacket(1, buf));
        Assert.Equal([0xFC, 0x03, 0x04], buf[..3]);
    }

    [Fact]
    public void LotusArchive_MarksOodleBlockedHeaderAndCompanionAsNeedsOodle()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"lotus_oodle_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            // Post-ensmallening 8-byte header + Oodle 0x8C magic payload
            static byte[] MakeOodleBlock(int decompLen)
            {
                byte[] payload = [0x8C, 0x06, 0x01, 0x02, 0x03];
                var block = new byte[8 + payload.Length];
                BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(0, 4), 0x80000000u | ((uint)payload.Length << 2));
                BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(4, 4), ((uint)decompLen << 5) | 0x1u);
                payload.CopyTo(block, 8);
                return block;
            }

            static void WritePair(string dir, char prefix, byte[] cacheBytes, int decompLen, string nodeName)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{prefix}.Oodle.cache"), cacheBytes);
                using var ms = new MemoryStream();
                ms.Write(new byte[8]);
                ms.Write(BuildTocEntry(-1, 100, 0, 0, 0, "Lotus"));
                ms.Write(BuildTocEntry(0, 100, cacheBytes.Length, decompLen, 1, nodeName));
                File.WriteAllBytes(Path.Combine(dir, $"{prefix}.Oodle.toc"), ms.ToArray());
            }

            // Case 1: header itself is Oodle-compressed
            byte[] hOodle = MakeOodleBlock(128);
            WritePair(tmp, 'H', hOodle, 128, "blocked_hdr.wav");

            using var archive1 = new LotusArchive(tmp);
            var h1 = archive1.EnumerateAudio().ToList();
            Assert.Single(h1);
            Assert.True(h1[0].Entry.RequiresOodle);
            Assert.Equal(Awc.Audio.AwcCodecSupport.NeedsOodle, Awc.Audio.AwcCodecs.Support(h1[0].Entry));
            Assert.Contains(archive1.GetInfoRows(h1[0]), r => r.Value.Contains("Oodle", StringComparison.OrdinalIgnoreCase));

            // Case 2: uncompressed header, Oodle-compressed F companion payload
            string tmp2 = Path.Combine(Path.GetTempPath(), $"lotus_oodle2_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmp2);
            try
            {
                byte[] plainHdr = BuildRawAudioHeader(0x8B, 0x01, 48000, 16, 2, 192000, 4, 0, 1024);
                WritePair(tmp2, 'H', plainHdr, plainHdr.Length, "blocked_f.wav");
                byte[] fOodle = MakeOodleBlock(1024);
                WritePair(tmp2, 'F', fOodle, 1024, "blocked_f.wav");

                using var archive2 = new LotusArchive(tmp2);
                var h2 = archive2.EnumerateAudio().ToList();
                Assert.Single(h2);
                Assert.True(h2[0].Entry.RequiresOodle);
                Assert.Equal(Awc.Audio.AwcCodecSupport.NeedsOodle, Awc.Audio.AwcCodecs.Support(h2[0].Entry));
            }
            finally
            {
                if (Directory.Exists(tmp2)) Directory.Delete(tmp2, recursive: true);
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }
}
