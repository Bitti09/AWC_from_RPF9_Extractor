using System.Buffers.Binary;

namespace Awc.Plugin.Rage.Rpf;

/// <summary>
/// Decodes the RPF9 table of contents. The archive carries a 16-byte table cipher
/// and a short multi-span CBC layout around it; the tables, contexts and header IV
/// are read from the user's own game executable (see <see cref="Rpf9KeySource"/>).
/// </summary>
public sealed class Rpf9Cipher
{
    private const int BlockSize = 16;
    private const int HeaderSpanSize = 0x160;
    private const int IndexContextIndex = 6;
    private const int FallbackDataIvOffset = 0x26;
    private const int MiddleRounds = 13;

    // byte word / shift used by the final table lookup for each output byte
    private static readonly int[] FinalWord = [0, 3, 2, 1, 1, 0, 3, 2, 2, 1, 0, 3, 3, 2, 1, 0];
    private static readonly int[] FinalShift = [24, 16, 8, 0, 24, 16, 8, 0, 24, 16, 8, 0, 24, 16, 8, 0];

    private readonly byte[] _byteTables;     // 16 lanes x 256 bytes
    private readonly uint[][] _mixTables;    // 16 tables x 256 words
    private readonly Context[] _contexts;    // 8 contexts
    private readonly byte[] _headerIv;       // 16 bytes

    public sealed class Context
    {
        public uint[] RoundKeys { get; } = new uint[56];
        public byte[] SBoxes { get; } = new byte[0x1000];
        public byte[] SeedIv { get; } = new byte[16];
    }

    public Rpf9PayloadCipher? Payload { get; }

    public int ContextCount => _contexts.Length;

    internal Rpf9Cipher(byte[] tableBytes, byte[] contextBytes, ReadOnlySpan<byte> headerIv, Rpf9PayloadCipher? payload)
    {
        if (tableBytes.Length < 0x5000)
            throw new InvalidDataException("RPF9 cipher tables are too short.");
        if (contextBytes.Length < 8 * 0x1100)
            throw new InvalidDataException("RPF9 cipher contexts are too short.");
        if (headerIv.Length < BlockSize)
            throw new InvalidDataException("RPF9 header IV is too short.");

        _byteTables = tableBytes.AsSpan(0, 0x1000).ToArray();
        _mixTables = new uint[16][];
        for (int table = 0; table < 16; table++)
        {
            var values = new uint[256];
            int start = 0x1000 + table * 0x400;
            for (int i = 0; i < 256; i++)
                values[i] = BinaryPrimitives.ReadUInt32LittleEndian(tableBytes.AsSpan(start + i * 4, 4));
            _mixTables[table] = values;
        }

        _contexts = new Context[8];
        for (int n = 0; n < _contexts.Length; n++)
        {
            int start = n * 0x1100;
            var context = new Context();
            for (int i = 0; i < 56; i++)
                context.RoundKeys[i] = BinaryPrimitives.ReadUInt32LittleEndian(contextBytes.AsSpan(start + i * 4, 4));
            contextBytes.AsSpan(start + 0xF0, 0x1000).CopyTo(context.SBoxes);
            contextBytes.AsSpan(start + 0x10F0, 16).CopyTo(context.SeedIv);
            _contexts[n] = context;
        }

        _headerIv = headerIv[..BlockSize].ToArray();
        Payload = payload;
    }

    internal static void ValidateContexts(byte[] contextBytes)
    {
        var seen = new bool[256];
        for (int n = 0; n < 8; n++)
        {
            int start = n * 0x1100 + 0xF0;
            for (int lane = 0; lane < 16; lane++)
            {
                Array.Clear(seen);
                int table = start + lane * 256;
                for (int i = 0; i < 256; i++)
                    seen[contextBytes[table + i]] = true;
                for (int v = 0; v < 256; v++)
                {
                    if (!seen[v])
                        throw new InvalidDataException("RPF9 context data found in the executable is not valid.");
                }
            }
        }
    }

    /// <summary>
    /// Decrypts the TOC bytes (from file offset 0x40 to the end of the header) in place.
    /// <paramref name="header64"/> is the clear 64-byte archive header.
    /// </summary>
    public void DecodeToc(ReadOnlySpan<byte> header64, Span<byte> toc)
    {
        if (header64.Length < 64)
            throw new ArgumentException("RPF9 header must be 64 bytes.", nameof(header64));
        if (toc.Length < BlockSize || toc.Length % BlockSize != 0)
            throw new InvalidDataException("RPF9 table of contents is not block aligned.");

        int headerSpan = Math.Min(HeaderSpanSize, toc.Length);
        DecryptCbc(toc[..headerSpan], _contexts[IndexContextIndex], _headerIv);
        if (toc.Length <= HeaderSpanSize)
            return;

        ReadOnlySpan<byte> decodedHeader = toc[..headerSpan];
        var dataIv = new byte[BlockSize];
        int ivOffset = FindDataIvOffset(decodedHeader);
        if (ivOffset < 0 || ivOffset + BlockSize > headerSpan)
            ivOffset = FallbackDataIvOffset;
        decodedHeader.Slice(ivOffset, BlockSize).CopyTo(dataIv);

        long splitAt = (long)BinaryPrimitives.ReadUInt32LittleEndian(header64[8..12]) - 0x40;
        int contextIndex = ChooseDataContext(toc, decodedHeader, dataIv);
        Context dataContext = _contexts[contextIndex];

        if (splitAt > HeaderSpanSize && splitAt < toc.Length)
        {
            int split = (int)splitAt;
            DecryptCbc(toc[HeaderSpanSize..split], dataContext, dataIv);
            DecryptCbc(toc[split..], dataContext, dataIv);
        }
        else
        {
            DecryptCbc(toc[HeaderSpanSize..], dataContext, dataIv);
        }
    }

    private static int FindDataIvOffset(ReadOnlySpan<byte> header)
    {
        for (int offset = 0x18; offset + 0x16 <= header.Length && offset < 0x80; offset += 8)
        {
            if (header[offset + 3] == 0x10 && header[offset + 2] == 0 && header[offset + 1] == 0 &&
                BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(offset + 4, 2)) == 0x0010)
            {
                return offset + 6;
            }
        }
        return -1;
    }

    private int ChooseDataContext(ReadOnlySpan<byte> encryptedToc, ReadOnlySpan<byte> decodedHeader, ReadOnlySpan<byte> dataIv)
    {
        var sections = ReadSections(decodedHeader);
        long lowSection = long.MaxValue;
        long highSection = 0;
        foreach (var section in sections)
        {
            if (section.Target <= HeaderSpanSize || section.Target >= encryptedToc.Length)
                continue;
            lowSection = Math.Min(lowSection, section.Target);
            highSection = Math.Max(highSection, section.Target);
        }
        if (highSection == 0)
        {
            lowSection = HeaderSpanSize + 16;
            highSection = lowSection;
        }

        int first = (int)Math.Max(HeaderSpanSize + 16, (highSection - 0x40) & ~0xFL);
        int last = (int)Math.Min(encryptedToc.Length, ((highSection + 0x2000) + 15) & ~0xFL) & ~0xF;
        if (last - first >= 0x30)
        {
            var window = new byte[last - first];
            int match = -1;
            bool ambiguous = false;
            for (int c = 0; c < _contexts.Length; c++)
            {
                encryptedToc[first..last].CopyTo(window);
                DecryptCbc(window, _contexts[c], encryptedToc.Slice(first - BlockSize, BlockSize));
                if (FindSlotDescriptor(window) >= 0)
                {
                    if (match >= 0)
                    {
                        ambiguous = true;
                        break;
                    }
                    match = c;
                }
            }
            if (!ambiguous && match >= 0)
                return match;
        }

        int probeLength = Math.Min(0x200, encryptedToc.Length - HeaderSpanSize) & ~0xF;
        if (probeLength <= 0)
            return IndexContextIndex;
        var probe = new byte[probeLength];
        int best = IndexContextIndex;
        int bestZeroes = -1;
        for (int c = 0; c < _contexts.Length; c++)
        {
            encryptedToc.Slice(HeaderSpanSize, probeLength).CopyTo(probe);
            DecryptCbc(probe, _contexts[c], dataIv);
            int zeroes = 0;
            foreach (byte value in probe)
                if (value == 0)
                    zeroes++;
            if (zeroes > bestZeroes)
            {
                bestZeroes = zeroes;
                best = c;
            }
        }
        return best;
    }

    private static List<(uint Type, long Target)> ReadSections(ReadOnlySpan<byte> decodedHeader)
    {
        var result = new List<(uint Type, long Target)>();
        for (int offset = 0x08; offset + 8 <= decodedHeader.Length && offset < 0x100; offset += 8)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(decodedHeader.Slice(offset, 4));
            if ((type >> 24) == 0x10 || type == 0)
                break;
            if ((type & 0xFFFF0000) == 0x00010000)
            {
                uint relative = BinaryPrimitives.ReadUInt32LittleEndian(decodedHeader.Slice(offset + 4, 4));
                result.Add((type, offset + 0x18L + relative));
            }
        }
        return result;
    }

    private static int FindSlotDescriptor(ReadOnlySpan<byte> data)
    {
        for (int at = 0; at + Rpf9TocParser.DescriptorSize <= data.Length; at += 8)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(at, 8)) == Rpf9TocParser.SlotTag &&
                Rpf9TocParser.LooksLikeDescriptor(data, at))
            {
                return at;
            }
        }
        return -1;
    }

    private void DecryptCbc(Span<byte> data, Context context, ReadOnlySpan<byte> iv)
    {
        Span<byte> previous = stackalloc byte[BlockSize];
        Span<byte> cipherBlock = stackalloc byte[BlockSize];
        Span<byte> plain = stackalloc byte[BlockSize];
        iv[..BlockSize].CopyTo(previous);

        int blocks = data.Length / BlockSize;
        for (int blockIndex = 0; blockIndex < blocks; blockIndex++)
        {
            Span<byte> block = data.Slice(blockIndex * BlockSize, BlockSize);
            block.CopyTo(cipherBlock);
            DecryptBlock(block, context, plain);
            for (int i = 0; i < BlockSize; i++)
                block[i] = (byte)(plain[i] ^ previous[i]);
            cipherBlock.CopyTo(previous);
        }
    }

    private void DecryptBlock(ReadOnlySpan<byte> input, Context context, Span<byte> output)
    {
        Span<uint> words = stackalloc uint[4];
        for (int word = 0; word < 4; word++)
        {
            int laneBase = word * 4;
            uint value = 0;
            for (int byteIndex = 0; byteIndex < 4; byteIndex++)
            {
                byte substituted = _byteTables[(laneBase + byteIndex) * 256 + input[laneBase + byteIndex]];
                value |= (uint)substituted << (24 - byteIndex * 8);
            }
            words[word] = value ^ context.RoundKeys[word];
        }

        uint[] keys = context.RoundKeys;
        for (int round = 1; round <= MiddleRounds; round++)
        {
            uint a = words[0], b = words[1], c = words[2], d = words[3];
            uint mix0 = _mixTables[10][(c >> 8) & 0xFF] ^ _mixTables[13][(d >> 16) & 0xFF] ^
                        _mixTables[0][(a >> 24) & 0xFF] ^ _mixTables[7][b & 0xFF] ^ keys[round * 4];
            uint mix1 = _mixTables[1][(a >> 16) & 0xFF] ^ _mixTables[14][(d >> 8) & 0xFF] ^
                        _mixTables[4][(b >> 24) & 0xFF] ^ _mixTables[11][c & 0xFF] ^ keys[round * 4 + 1];
            uint mix2 = _mixTables[5][(b >> 16) & 0xFF] ^ _mixTables[2][(a >> 8) & 0xFF] ^
                        _mixTables[8][(c >> 24) & 0xFF] ^ _mixTables[15][d & 0xFF] ^ keys[round * 4 + 2];
            uint mix3 = _mixTables[9][(c >> 16) & 0xFF] ^ _mixTables[6][(b >> 8) & 0xFF] ^
                        _mixTables[12][(d >> 24) & 0xFF] ^ _mixTables[3][a & 0xFF] ^ keys[round * 4 + 3];
            words[0] = mix0;
            words[1] = mix1;
            words[2] = mix2;
            words[3] = mix3;
        }

        byte[] sboxes = context.SBoxes;
        for (int i = 0; i < BlockSize; i++)
        {
            uint value = words[FinalWord[i]];
            int shift = FinalShift[i];
            int selected = (int)((value >> shift) & 0xFF);
            output[i] = sboxes[i * 256 + selected];
        }
    }
}

/// <summary>
/// Optional cipher for encrypted member payloads. It uses its own table set and
/// CTR keystream descriptors; both are read from the user's executable.
/// </summary>
public sealed class Rpf9PayloadCipher
{
    private const int BlockSize = 16;
    private const uint KeyKind = 0x2718ce5d;

    private static readonly int[] RoundOrder = [0, 5, 10, 15, 3, 4, 9, 14, 2, 7, 8, 13, 1, 6, 11, 12];
    private static readonly int[] OutputOrder = [0, 5, 10, 15, 4, 9, 14, 3, 8, 13, 2, 7, 12, 1, 6, 11];

    public sealed class Key
    {
        public uint Kind { get; init; }
        public uint[] Words { get; init; } = [];
        public byte[] Output { get; init; } = [];
    }

    private readonly byte[] _input;       // 16 lanes x 256 bytes
    private readonly uint[] _mixed;       // 16 tables x 256 words
    private readonly Dictionary<uint, Key> _keys;

    public bool IsReady => _keys.Count > 0;

    internal Rpf9PayloadCipher(byte[] input, uint[] mixed, Dictionary<uint, Key> keys)
    {
        _input = input;
        _mixed = mixed;
        _keys = keys;
    }

    public bool TryDecrypt(Span<byte> data, long decodedSize, ReadOnlySpan<byte> descriptor)
    {
        if (!IsReady || descriptor.Length < 0x40)
            return false;
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(descriptor);
        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[4..6]);
        if (mode != 17 || !_keys.TryGetValue(id, out Key? key) || key.Kind != KeyKind)
            return false;

        ReadOnlySpan<byte> iv = descriptor.Slice(6, BlockSize);
        ulong prefix = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[24..32]);
        ulong encryptedRun = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[32..40]);
        ulong clearRun = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[40..48]);
        ulong suffix = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[48..56]);
        ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[56..64]);
        ulong logicalLength = (flags & 4) != 0 ? (ulong)decodedSize : (ulong)data.Length;
        int total = (int)Math.Min(logicalLength, (ulong)data.Length);
        if (total <= 0)
            return true;

        int first = (int)Math.Min(prefix, (ulong)total);
        int last = (int)Math.Min((ulong)total, Math.Max(prefix, logicalLength - Math.Min(suffix, logicalLength)));

        ApplyKeystream(data[..first], 0, iv, key);
        int pos = first;
        while (encryptedRun > 0 && pos < last)
        {
            int run = (int)Math.Min(encryptedRun, (ulong)(last - pos));
            ApplyKeystream(data.Slice(pos, run), pos, iv, key);
            pos += run;
            pos += (int)Math.Min(clearRun, (ulong)(last - pos));
        }
        ApplyKeystream(data.Slice(last, total - last), last, iv, key);
        return true;
    }

    private void ApplyKeystream(Span<byte> data, int startOffset, ReadOnlySpan<byte> iv, Key key)
    {
        Span<byte> counter = stackalloc byte[BlockSize];
        Span<byte> mask = stackalloc byte[BlockSize];
        UInt128 initial = BinaryPrimitives.ReadUInt128BigEndian(iv);
        for (int pos = 0; pos < data.Length;)
        {
            int absolute = startOffset + pos;
            int inBlock = absolute & 0xF;
            unchecked
            {
                BinaryPrimitives.WriteUInt128BigEndian(counter, initial + (ulong)(absolute / BlockSize));
            }
            TransformBlock(counter, mask, key);
            int count = Math.Min(BlockSize - inBlock, data.Length - pos);
            for (int i = 0; i < count; i++)
                data[pos + i] ^= mask[inBlock + i];
            pos += count;
        }
    }

    private void TransformBlock(ReadOnlySpan<byte> input, Span<byte> output, Key key)
    {
        Span<byte> state = stackalloc byte[BlockSize];
        Span<uint> mixed = stackalloc uint[16];
        for (int i = 0; i < BlockSize; i++)
            state[i] = _input[i * 256 + input[i]];
        for (int group = 0; group < 4; group++)
        {
            uint word = BinaryPrimitives.ReadUInt32BigEndian(state.Slice(group * 4, 4)) ^ key.Words[group];
            BinaryPrimitives.WriteUInt32BigEndian(state.Slice(group * 4, 4), word);
        }
        for (int round = 1; round <= 13; round++)
        {
            for (int i = 0; i < 16; i++)
                mixed[i] = _mixed[i * 256 + state[i]];
            for (int group = 0; group < 4; group++)
            {
                int j = group * 4;
                uint word = mixed[RoundOrder[j]] ^ mixed[RoundOrder[j + 1]] ^
                            mixed[RoundOrder[j + 2]] ^ mixed[RoundOrder[j + 3]] ^
                            key.Words[round * 4 + group];
                BinaryPrimitives.WriteUInt32BigEndian(state.Slice(j, 4), word);
            }
        }
        for (int i = 0; i < BlockSize; i++)
            output[i] = key.Output[i * 256 + state[OutputOrder[i]]];
    }
}
