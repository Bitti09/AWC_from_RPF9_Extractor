using System.Buffers.Binary;
using System.IO.Compression;
using Awc.Plugin.Rage.Rpf;
using Xunit;

namespace Awc.Tests;

public sealed class Rpf9Tests
{
    [Fact]
    public void ResourceUnpack_DecodesZlibPages_RawChunks_Tail_AndRawDeflate()
    {
        var page1Content = new byte[0x10000];
        Array.Fill(page1Content, (byte)'A');
        var page2Content = new byte[0x10000];
        Array.Fill(page2Content, (byte)'B');
        var rawChunk = new byte[0x10000];
        Array.Fill(rawChunk, (byte)0xAA);
        var tail = Enumerable.Range(0, 100).Select(i => (byte)(i * 3)).ToArray();

        var stored = new List<byte>(new byte[16]);
        AddAligned(stored, Zlib(page1Content));
        stored.AddRange(rawChunk);
        AddAligned(stored, Zlib(page2Content));
        stored.AddRange(tail);

        byte[]? unpacked = Rpf9Resource.Unpack(stored.ToArray(), page1Content.Length * 2L, rawChunk.Length + tail.Length);
        Assert.NotNull(unpacked);
        byte[] expected = [.. page1Content, .. rawChunk, .. page2Content, .. tail];
        Assert.Equal(expected, unpacked);

        var deflatedContent = Enumerable.Range(0, 210).Select(i => (byte)(i % 7)).ToArray();
        byte[] compressedDeflate = Deflate(deflatedContent);
        var deflatedStored = new byte[16 + compressedDeflate.Length];
        compressedDeflate.CopyTo(deflatedStored, 16);
        byte[]? deflated = Rpf9Resource.Unpack(deflatedStored, deflatedContent.Length, 0);
        Assert.Equal(deflatedContent, deflated);

        // A single raw-deflate member larger than one 64 KiB page must decode in one stream.
        var largeDeflatedContent = new byte[300_000];
        for (int i = 0; i < largeDeflatedContent.Length; i++)
            largeDeflatedContent[i] = (byte)(i % 32);
        byte[] compressedLarge = Deflate(largeDeflatedContent);
        var largeDeflatedStored = new byte[16 + compressedLarge.Length];
        compressedLarge.CopyTo(largeDeflatedStored, 16);
        byte[]? largeDeflated = Rpf9Resource.Unpack(largeDeflatedStored, largeDeflatedContent.Length, 0);
        Assert.Equal(largeDeflatedContent, largeDeflated);
    }

    private static void AddAligned(List<byte> destination, byte[] data)
    {
        destination.AddRange(data);
        while (destination.Count % 16 != 0)
            destination.Add(0);
    }

    private static byte[] Zlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    private static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return ms.ToArray();
    }

    [Fact]
    public void Extensions_MapCodesAndPlatformLetters()
    {
        Assert.Equal(".rpf", Rpf9Extensions.Name(0));
        Assert.Equal(".ztd", Rpf9Extensions.Name(5));
        Assert.Equal(".ptd", Rpf9Extensions.Name(5, 'p'));
        Assert.Equal(".zscript", Rpf9Extensions.Name(89));
        Assert.Equal(".pscript", Rpf9Extensions.Name(89, 'p'));
        Assert.Equal(".zvert", Rpf9Extensions.Name(18));
        Assert.Equal(".iasf", Rpf9Extensions.Name(92, 'p'));
        Assert.Equal(".rdb", Rpf9Extensions.Name(97, 'p'));
        Assert.Null(Rpf9Extensions.Name(19));
        Assert.Null(Rpf9Extensions.Name(200));
    }

    [Fact]
    public void TocParser_ReadsColumnsSlotsAndResourceMetadata()
    {
        const int DataStart = 0x40;
        const int ArchiveSize = 0x100000;
        const int Directory = 0x170;
        const int TableBase = Directory + 6 * Rpf9TocParser.DescriptorSize;
        const int DataBase = TableBase + 16;
        var toc = new byte[0x400];

        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(0x08), 0x00010009);
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(0x0C), Directory - 0x20);

        var columns = new (ulong Tag, int Rows, int Offset, int Stride, int Flags)[]
        {
            (Rpf9TocParser.EntryTag, 2, 0x00, 0x18, 0),
            (Rpf9TocParser.PathHashTag, 2, 0x30, 0x08, 0),
            (Rpf9TocParser.ResourceTag, 1, 0x40, 0x14, 0),
            (Rpf9TocParser.EncryptionTag, 1, 0x58, 0x40, 0),
            (Rpf9TocParser.ChunkTag, 2, 0x98, 0x08, 0),
        };
        for (int i = 0; i < columns.Length; i++)
            WriteDescriptor(toc, Directory + i * 0x18, columns[i].Tag, columns[i].Rows,
                columns[i].Offset, columns[i].Stride, columns[i].Flags);
        WriteDescriptor(toc, Directory + 5 * 0x18, Rpf9TocParser.SlotTag, 2, 0, 1, 1);

        // Slot rows: [entry, path hash, resource, encryption, chunk].
        toc[TableBase + 0] = 0;
        toc[TableBase + 1] = 0;
        toc[TableBase + 2] = 0xFF;
        toc[TableBase + 3] = 0;
        toc[TableBase + 4] = 0;
        toc[TableBase + 5] = 0xFF;
        toc[TableBase + 6] = 1;
        toc[TableBase + 7] = 0;
        toc[TableBase + 8] = 0xFF;
        toc[TableBase + 9] = 0xFF;

        int entry = DataBase;
        ulong q0 = 0x100UL | ((ulong)12 << 40);
        BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(entry), q0);
        BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(entry + 8), 0x80);
        BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(entry + 16), 0x1234);
        BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(DataBase + 0x30), 0x1122334455667788);
        BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(DataBase + 0x38), 0x99AABBCCDDEEFF00);

        int resource = DataBase + 0x40;
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(resource), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(resource + 4), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(resource + 8), 0x300);
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(resource + 12), 0x400);
        toc[resource + 16] = 89;

        for (int i = 0; i < 0x40; i++)
            toc[DataBase + 0x58 + i] = (byte)i;
        BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(DataBase + 0x98), 1);

        var entries = Rpf9TocParser.Parse(toc, DataStart, ArchiveSize);
        Assert.Equal(2, entries.Count);

        var plain = entries[0];
        Assert.Equal(0, plain.Slot);
        Assert.Equal(0x1122334455667788UL, plain.PathHash);
        Assert.Equal(0x1000L, plain.Offset);
        Assert.Equal(0x800L, plain.Stored);
        Assert.Equal(0x1234L, plain.Size);
        Assert.Equal((byte)12, plain.ExtensionCode);
        Assert.False(plain.IsResource);
        Assert.True(plain.HasEncryption);
        Assert.Equal(Enumerable.Range(0, 0x40).Select(i => (byte)i).ToArray(), plain.EncryptionDescriptor);
        Assert.True(plain.HasChunks);

        var res = entries[1];
        Assert.Equal(1, res.Slot);
        Assert.Equal(0x99AABBCCDDEEFF00UL, res.PathHash);
        Assert.Equal(0x4000L, res.Offset);
        Assert.Equal(0x3000L, res.Stored);
        Assert.Equal(0x1000L, res.SystemSize);
        Assert.Equal(0x2000L, res.GraphicsSize);
        Assert.Equal(0x3000L, res.Size);
        Assert.Equal((byte)89, res.ExtensionCode);
        Assert.True(res.IsResource);
        Assert.False(res.HasEncryption);
        Assert.False(res.HasChunks);
    }

    private static void WriteDescriptor(byte[] data, int at, ulong tag, int rows, int offset, int stride, int flags)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(at), tag);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at + 8), (uint)rows);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at + 12), (uint)offset);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at + 16), (ushort)stride);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at + 18), (ushort)flags);
    }

    [Fact]
    public void Cipher_CbcChaining_AndPayloadCtrUseDescriptorRuns()
    {
        var tableBytes = new byte[0x5000];
        var contextBytes = new byte[8 * 0x1100];
        var iv = new byte[16];
        for (int i = 0; i < 16; i++) iv[i] = (byte)i;
        var cipher = new Rpf9Cipher(tableBytes, contextBytes, iv, payload: null);

        var toc = new byte[32];
        for (int i = 0; i < toc.Length; i++) toc[i] = (byte)(0x80 + i);
        byte[] originalFirstBlock = toc[..16].ToArray();
        var header = new byte[64];
        cipher.DecodeToc(header, toc);
        Assert.Equal(iv, toc[..16]);
        Assert.Equal(originalFirstBlock, toc[16..]);

        var input = new byte[0x1000];
        for (int lane = 0; lane < 16; lane++)
            for (int value = 0; value < 256; value++)
                input[lane * 256 + value] = (byte)value;
        var mixed = new uint[0x1000];
        var output = new byte[0x1000];
        for (int lane = 0; lane < 16; lane++)
            output[lane * 256] = (byte)(lane + 1);
        var key = new Rpf9PayloadCipher.Key
        {
            Kind = 0x2718ce5d,
            Words = new uint[60],
            Output = output,
        };
        var payload = new Rpf9PayloadCipher(input, mixed, new Dictionary<uint, Rpf9PayloadCipher.Key> { [7] = key });

        byte[] descriptor = Descriptor(id: 7, mode: 17, prefix: 3, encryptedRun: 5, clearRun: 2, suffix: 4, flags: 0);
        var data = new byte[32];
        Assert.True(payload.TryDecrypt(data, data.Length, descriptor));
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)i;
        Assert.True(payload.TryDecrypt(data, data.Length, descriptor));

        var expected = new byte[32];
        for (int i = 0; i < 32; i++) expected[i] = (byte)i;
        bool EncryptedAt(int position) =>
            position < 3 ||
            (position >= 3 && position < 28 && (position - 3) % 7 < 5) ||
            position >= 28;
        for (int i = 0; i < 32; i++)
            if (EncryptedAt(i))
                expected[i] ^= (byte)((i & 0xF) + 1);
        Assert.Equal(expected, data);

        Assert.False(payload.TryDecrypt(new byte[4], 4, Descriptor(id: 7, mode: 16)));
        Assert.False(payload.TryDecrypt(new byte[4], 4, Descriptor(id: 8, mode: 17)));
    }

    private static byte[] Descriptor(uint id, ushort mode, ulong prefix = 0, ulong encryptedRun = 0,
        ulong clearRun = 0, ulong suffix = 0, ulong flags = 0)
    {
        var descriptor = new byte[0x40];
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor, id);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(4), mode);
        for (int i = 0; i < 16; i++) descriptor[6 + i] = (byte)(i + 1);
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor.AsSpan(24), prefix);
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor.AsSpan(32), encryptedRun);
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor.AsSpan(40), clearRun);
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor.AsSpan(48), suffix);
        BinaryPrimitives.WriteUInt64LittleEndian(descriptor.AsSpan(56), flags);
        return descriptor;
    }

    [Fact]
    public void Scanner_FallsBackToRawScan_WhenNoExecutableIsAvailable()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"rpf9_scan_{Guid.NewGuid():N}");
        string path = Path.Combine(dir, "audio.rpf");
        Directory.CreateDirectory(dir);
        try
        {
            var payload = "raw scan fallback payload"u8.ToArray();
            var compressed = Zlib(payload);
            var archive = new byte[0x80 + ((compressed.Length + 15) & ~15)];
            "9FPR"u8.CopyTo(archive);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(4), 0x80);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(0x24), 1);
            compressed.CopyTo(archive, 0x80);
            File.WriteAllBytes(path, archive);

            var index = Rpf9Scanner.Scan(path);
            Assert.Equal("scan", index.Mode);
            Assert.NotNull(index.FallbackReason);
            var entry = Assert.Single(index.Entries);
            Assert.Equal("zlib", entry.Kind);
            Assert.Equal(payload.Length, entry.Size);
            Assert.Equal("raw scan fallback payload", System.Text.Encoding.UTF8.GetString(Rpf9Scanner.ReadMember(path, entry)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Scanner_MemberName_UsesPathHashAndPlatformExtension()
    {
        var index = new RpfIndex("archive.rpf", 0, [new RpfArchiveInfo()], [])
        {
            Mode = "toc",
            Platform = "PlayStation 5",
        };
        var entry = new RpfEntry
        {
            Kind = "resource",
            Slot = 3,
            PathHash = 0x123456789ABCDEF0,
            ExtensionCode = 5,
            IsResource = true,
        };
        Assert.Equal("toc/123456789abcdef0.ptd", Rpf9Scanner.MemberName(index, entry));
    }
}
