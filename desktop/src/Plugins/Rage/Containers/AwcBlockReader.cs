using System.Buffers.Binary;
using Awc.Core.Audio;

namespace Awc.Plugin.Rage.Containers;

/// <summary>One parsed Opus packet inside a block: span relative to the block buffer plus its duration.</summary>
public readonly record struct AwcPacketRef(int Offset, int Length, int Frames);

/// <summary>
/// The 24-byte per-sub-stream block header of a music AWC (spec: "Music streams: sub-streams"):
/// u32 <c>start_entry</c>, u32 count of 2 KiB blocks, u32 <c>skip_samples</c> at +0x08,
/// u32 <c>block_samples</c> at +0x0C (the block's interleaved sample budget), u32 0, u32 0.
/// </summary>
public readonly record struct AwcSubStreamHeader(
    uint StartEntry,
    int SubBlockCount,
    uint SkipSamples,
    uint BlockSamples)
{
    public static AwcSubStreamHeader Read(ReadOnlySpan<byte> block, int subStreamIndex)
    {
        int at = AwcBlockReader.SubStreamHeaderSize * subStreamIndex;
        return new AwcSubStreamHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at, 4)),
            BinaryPrimitives.ReadInt32LittleEndian(block.Slice(at + 4, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at + 8, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at + 12, 4)));
    }
}

/// <summary>
/// Per-sub-stream decoder state carried across the blocks of a music AWC: the budget-retained tail
/// packets of the previous block (for the byte-for-byte overlap match) and how far the previous
/// block fell short of its frame budget (for the shortfall correction).
/// </summary>
public sealed class AwcSubStreamState
{
    public const int MaxTailPackets = 64;
    public const int MaxTailBytes = 64 * 1024;

    /// <summary>The previous block's budget-retained packets (in order).</summary>
    public byte[][] PrevTail { get; internal set; } = [];

    /// <summary>Frames the previous block fell short of its budget, measured before prefix removal.</summary>
    public int PrevShortfall { get; set; }

    /// <summary>Emitted 48 kHz frames so far (the continuous timeline the packets play on).</summary>
    public long EmittedFrames { get; set; }

    /// <summary>
    /// Stores the block's budget-retained packets (the first <paramref name="end"/> of
    /// <paramref name="packets"/>) as the tail the next block's overlap matches against.
    /// </summary>
    public void SetTail(ReadOnlySpan<byte> block, ReadOnlySpan<AwcPacketRef> packets, int end)
    {
        // Keep at most the last MaxTailPackets packets / MaxTailBytes, walking backwards so the
        // most recent packets (the ones the next block's overlap matches) survive a cap.
        var tail = new List<byte[]>();
        int bytes = 0;
        for (int i = end - 1; i >= 0; i--)
        {
            if (tail.Count >= MaxTailPackets || bytes + packets[i].Length > MaxTailBytes)
            {
                break;
            }

            tail.Add(block.Slice(packets[i].Offset, packets[i].Length).ToArray());
            bytes += packets[i].Length;
        }

        tail.Reverse();
        PrevTail = [.. tail];
    }
}

/// <summary>
/// Shared reader for the 2 KiB packet framing and the music block budget/overlap rules
/// (spec: "Data framing" and "Music streams: sub-streams"), used by <see cref="AwcFile.Feed"/>,
/// <see cref="Awc.Audio.MusicOpusPacketSource"/>, <see cref="Awc.Audio.RawBankOpusPacketSource"/>,
/// <see cref="Awc.Plugin.Rage.Score.ScoreCatalogBuilder"/> and the pack exporters.
/// </summary>
public static class AwcBlockReader
{
    public const int SubBlockSize = 0x800;
    public const int SubStreamHeaderSize = 0x18;

    /// <summary>
    /// Parses the <c>u16 length + packet</c> records of one 2 KiB sub-block into
    /// <paramref name="packets"/> (offsets relative to <paramref name="block"/>, which starts at
    /// the sub-block). Returns the packet count; stops at a zero length or a malformed record.
    /// </summary>
    public static int ParseSubBlockPackets(
        ReadOnlySpan<byte> block,
        int blockOffset,
        int blockLength,
        Span<AwcPacketRef> packets)
    {
        int p = blockOffset;
        int end = blockOffset + blockLength;
        int count = 0;
        while (p + 2 <= end)
        {
            ushort n = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(p, 2));
            if (n == 0 || p + 2 + n > end)
            {
                break;
            }

            int frames = OggOpusWriter.OpusPacketSamples(block.Slice(p + 2, n));
            if (count < packets.Length)
            {
                packets[count++] = new AwcPacketRef(p + 2, n, frames);
            }
            else
            {
                break; // more packets than the caller made room for: treat as malformed
            }

            p += 2 + n;
        }

        return count;
    }

    /// <summary>
    /// Applies the spec's budget and overlap rules to one block of one sub-stream. The frame
    /// budget <c>block_samples / channels</c> is applied starting at the first packet, before any
    /// leading packets are removed: the packet that reaches or crosses the budget is kept, later
    /// packets are dropped. Then a nonzero <paramref name="skipSamples"/> removes the leading
    /// whole packets that duplicate the previous block's budget-retained tail — matched
    /// byte-for-byte, accepting either the sample interpretation (skip / channels) or the raw
    /// skip count as frames; when neither matches and the previous block fell short of its
    /// budget, the shortfall is subtracted and the exact remainder prefix is dropped without a
    /// byte match. Returns (first packet to emit, end index (exclusive), shortfall in frames).
    /// </summary>
    public static (int First, int End, int Shortfall) TrimBlockPackets(
        ReadOnlySpan<byte> block,
        ReadOnlySpan<AwcPacketRef> packets,
        uint blockSamples,
        uint skipSamples,
        int channels,
        AwcSubStreamState state)
    {
        int m = packets.Length;

        // Step 1 — frame budget, before removing any leading packets.
        int end = m;
        int shortfall = 0;
        if (blockSamples > 0 && channels > 0)
        {
            long budget = blockSamples / (uint)channels;
            if (budget > 0)
            {
                long cum = 0;
                bool crossed = false;
                for (int i = 0; i < m; i++)
                {
                    cum += packets[i].Frames;
                    if (cum >= budget)
                    {
                        end = i + 1;
                        crossed = true;
                        break;
                    }
                }

                if (!crossed)
                {
                    shortfall = (int)Math.Min(int.MaxValue, budget - cum);
                }
            }
        }

        // Step 2 — overlap prefix removal.
        int drop = 0;
        if (skipSamples > 0 && end > 0)
        {
            int skipFrames = channels > 0 && skipSamples / (uint)channels <= int.MaxValue
                ? (int)(skipSamples / (uint)channels)
                : int.MaxValue;

            drop = MatchPrefixSum(block, packets, end, skipFrames, state.PrevTail);
            if (drop == 0)
            {
                // The reader also accepts the raw skip count in frames when it gives an exact match.
                int rawFrames = skipSamples <= int.MaxValue ? (int)skipSamples : int.MaxValue;
                drop = MatchPrefixSum(block, packets, end, rawFrames, state.PrevTail);
            }

            if (drop == 0 && state.PrevShortfall > 0)
            {
                // Shortfall correction: the previous block fell short of its budget, so its audio
                // ends earlier than declared and the overlap is smaller by exactly that amount.
                long rem = (long)skipFrames - state.PrevShortfall;
                if (rem > 0)
                {
                    drop = ExactPrefixSum(packets, end, rem); // no byte match required
                }
            }
        }

        return (drop, end, shortfall);
    }

    /// <summary>Largest k ≤ end with sum(frames[0..k)) == target, else 0.</summary>
    private static int ExactPrefixSum(ReadOnlySpan<AwcPacketRef> packets, int end, long target)
    {
        long cum = 0;
        for (int i = 0; i < end; i++)
        {
            cum += packets[i].Frames;
            if (cum == target) return i + 1;
            if (cum > target) return 0;
        }

        return 0;
    }

    /// <summary>
    /// Prefix of exactly <paramref name="target"/> frames whose packets match the last k of the
    /// previous block's retained tail byte-for-byte, else 0.
    /// </summary>
    private static int MatchPrefixSum(
        ReadOnlySpan<byte> block,
        ReadOnlySpan<AwcPacketRef> packets,
        int end,
        int target,
        byte[][] prevTail)
    {
        if (target <= 0 || prevTail.Length == 0) return 0;
        int k = ExactPrefixSum(packets, end, target);
        if (k == 0 || prevTail.Length < k) return 0;

        int start = prevTail.Length - k;
        for (int i = 0; i < k; i++)
        {
            if (!block.Slice(packets[i].Offset, packets[i].Length).SequenceEqual(prevTail[start + i]))
            {
                return 0;
            }
        }

        return k;
    }

    /// <summary>Reads the sub-stream's u32 seek table (one sample position per 2 KiB sub-block).</summary>
    public static uint[] ReadSeekTable(ReadOnlySpan<byte> block, int tableOffset, int count)
    {
        var table = new uint[count];
        for (int i = 0; i < count; i++)
        {
            int at = tableOffset + 4 * i;
            if (at + 4 > block.Length) break;
            table[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at, 4));
        }

        return table;
    }

    /// <summary>Where a sub-stream's 2 KiB sub-blocks start inside its block (after all seek tables).</summary>
    public static int DataStart(int subStreamCount, ReadOnlySpan<int> subBlockCounts)
    {
        long bytes = (long)SubStreamHeaderSize * subStreamCount;
        foreach (int c in subBlockCounts)
        {
            if (c > 0) bytes += 4L * c;
        }

        return (int)(((bytes + SubBlockSize - 1) / SubBlockSize) * SubBlockSize);
    }

    /// <summary>Offset of sub-stream <paramref name="subStreamIndex"/>'s seek table inside its block.</summary>
    public static int SeekTableOffset(int subStreamIndex, ReadOnlySpan<int> subBlockCounts)
    {
        long bytes = (long)SubStreamHeaderSize * subBlockCounts.Length;
        for (int c = 0; c < subStreamIndex && c < subBlockCounts.Length; c++)
        {
            if (subBlockCounts[c] > 0) bytes += 4L * subBlockCounts[c];
        }

        return (int)bytes;
    }
}
