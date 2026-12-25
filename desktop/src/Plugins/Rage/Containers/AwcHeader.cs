using System.Buffers.Binary;
using Awc.Core.Games;
using Awc.Plugin.Rage.Hashing;
using Awc.Core;

namespace Awc.Plugin.Rage.Containers;

/// <summary>
/// One chunk tag entry, decoded from the u64 <c>type:8 | size:28 | offset:28</c> tag word.
/// </summary>
public readonly record struct AwcChunk(byte Type, int Offset, int Size)
{
    public static AwcChunk Decode(ulong v) => new(
        (byte)(v >> 56),
        (int)(v & 0x0FFFFFFF),
        (int)((v >> 28) & 0x0FFFFFFF));
}

/// <summary>
/// Flag-driven parser for the ADAT header (spec: 03-audio-awc.md). After the fixed 16-byte header,
/// optional tables follow, selected by flag bits of the u32 at 0x04 (version | flags):
/// <list type="bullet">
/// <item><c>0x00400000</c> — one extra u32 word (u16 flag 0x0040),</item>
/// <item><c>0x00010000</c> — u16 first-chunk index per stream (u16 flag 0x0001),</item>
/// <item><c>0x00200000</c> — u32 × (stream_count + 1) table (u16 flag 0x0020),</item>
/// <item><c>0x00040000</c> — multi-channel / music variant, 512 KiB block framing (u16 flag 0x0004).</item>
/// </list>
/// Then the per-stream <c>id:29 | chunk_count:3</c> words and the chunk tag table. With the
/// first-chunk index present the tag table is shared and stream k owns
/// <c>[firstChunkIndex[k], firstChunkIndex[k+1])</c>; without it each stream carries its own
/// <c>chunk_count</c> tags in sequence (the speech layout).
/// </summary>
public sealed class AwcHeader
{
    /// <summary>Flag-bit constants exactly as they appear in the spec's u32 at 0x04.</summary>
    public const uint FlagExtraWord = 0x00400000;
    public const uint FlagFirstChunkIndex = 0x00010000;
    public const uint FlagOffsetTable = 0x00200000;
    public const uint FlagMusicFraming = 0x00040000;

    /// <summary>The raw u32 at 0x04: low u16 = version (1), high u16 = flags.</summary>
    public uint FlagBits { get; private set; }
    public uint StreamCount { get; private set; }
    public uint HeaderLength { get; private set; }
    public uint? ExtraWord { get; private set; }
    public ushort[] FirstChunkIndex { get; private set; } = [];
    public uint[] OffsetTable { get; private set; } = [];

    /// <summary>Per-stream raw words: <c>id:29 | chunk_count:3</c>.</summary>
    public uint[] StreamIdWords { get; private set; } = [];

    /// <summary>The shared tag table (only when the first-chunk index flag is present).</summary>
    public AwcChunk[] SharedTable { get; private set; } = [];

    /// <summary>Full chunk map per stream, in table order.</summary>
    public List<AwcChunk>[] Streams { get; private set; } = [];

    public ushort Flags => (ushort)(FlagBits >> 16);
    public bool HasFirstChunkIndex => (FlagBits & FlagFirstChunkIndex) != 0;
    public bool MusicFraming => (FlagBits & FlagMusicFraming) != 0;

    public uint StreamId(int index) => StreamIdWords[index] & Joaat.StreamIdMask;
    public int ChunkCount(int index) => (int)(StreamIdWords[index] >> 29);

    /// <summary>
    /// Parses the header structurally. Returns false on any inconsistency so the caller can fall
    /// back to the heuristic chunk scan; no container knowledge (file size, chunk semantics) is
    /// used here — that validation belongs to the container reader.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> head, out AwcHeader? header)
    {
        header = null;
        if (head.Length < 0x10 || !head[..4].SequenceEqual("ADAT"u8))
        {
            return false;
        }

        uint flagBits = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(head[8..]);
        uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(head[12..]);
        if ((flagBits & 0xFFFF) != 1 || count is < 1 or > 65536)
        {
            return false;
        }

        if (headerLen < 0x10 || headerLen > (uint)head.Length)
        {
            return false;
        }

        int n = (int)count;
        var h = new AwcHeader
        {
            FlagBits = flagBits,
            StreamCount = count,
            HeaderLength = headerLen,
        };

        int pos = 0x10;
        if ((flagBits & FlagExtraWord) != 0)
        {
            if (pos + 4 > headerLen) return false;
            h.ExtraWord = BinaryPrimitives.ReadUInt32LittleEndian(head[pos..]);
            pos += 4;
        }

        if ((flagBits & FlagFirstChunkIndex) != 0)
        {
            if (pos + 2 * n > headerLen) return false;
            h.FirstChunkIndex = new ushort[n];
            for (int i = 0; i < n; i++)
            {
                h.FirstChunkIndex[i] = BinaryPrimitives.ReadUInt16LittleEndian(head[(pos + 2 * i)..]);
            }

            pos += 2 * n;
        }

        if ((flagBits & FlagOffsetTable) != 0)
        {
            if (pos + 4 * (n + 1) > headerLen) return false;
            h.OffsetTable = new uint[n + 1];
            for (int i = 0; i <= n; i++)
            {
                h.OffsetTable[i] = BinaryPrimitives.ReadUInt32LittleEndian(head[(pos + 4 * i)..]);
            }

            pos += 4 * (n + 1);
        }

        if (pos + 4 * n > headerLen) return false;
        h.StreamIdWords = new uint[n];
        for (int i = 0; i < n; i++)
        {
            h.StreamIdWords[i] = BinaryPrimitives.ReadUInt32LittleEndian(head[(pos + 4 * i)..]);
        }

        pos += 4 * n;

        h.Streams = new List<AwcChunk>[n];
        if ((flagBits & FlagFirstChunkIndex) != 0)
        {
            // Shared tag table; stream k owns [FirstChunkIndex[k], FirstChunkIndex[k+1] or end).
            int rem = (int)(headerLen - pos);
            if (rem < 8 || rem % 8 != 0) return false;
            int total = rem / 8;
            h.SharedTable = new AwcChunk[total];
            for (int i = 0; i < total; i++)
            {
                h.SharedTable[i] = AwcChunk.Decode(BinaryPrimitives.ReadUInt64LittleEndian(head[(pos + 8 * i)..]));
            }

            for (int k = 0; k < n; k++)
            {
                int start = h.FirstChunkIndex[k];
                int end = k + 1 < n ? h.FirstChunkIndex[k + 1] : total;
                if (start < 0 || start > end || end > total) return false;
                h.Streams[k] = [.. h.SharedTable[start..end]];
            }
        }
        else
        {
            // Sequential per-stream tags (the speech layout): chunk_count comes from the id words
            // and the tag table has to end exactly at the header length.
            long total = 0;
            for (int i = 0; i < n; i++)
            {
                total += h.StreamIdWords[i] >> 29;
            }

            if (pos + 8 * total != headerLen) return false;
            for (int k = 0; k < n; k++)
            {
                int cnt = (int)(h.StreamIdWords[k] >> 29);
                var list = new List<AwcChunk>(cnt);
                for (int i = 0; i < cnt; i++, pos += 8)
                {
                    list.Add(AwcChunk.Decode(BinaryPrimitives.ReadUInt64LittleEndian(head[pos..])));
                }

                h.Streams[k] = list;
            }
        }

        header = h;
        return true;
    }
}

/// <summary>
/// Typed reader for the format chunk <c>0x76</c> in all three documented sizes (20 / 24 / 32 bytes).
/// <list type="bullet">
/// <item>20/24-byte forms (GTA V): u32 sample count, u32 loop point, u16 sample rate, s16 headroom,
/// u16 loop begin, u16 loop end, u16 play end, u8 play begin, u8 codec (0x00 = Opus), optional u32 peak.</item>
/// <item>32-byte form (GTA VI, verified via vicerpf): u32 sample count (+0x00), u32 loop start
/// (+0x04, 0xFFFFFFFF = none), u16 sample rate (+0x08), s16 headroom (+0x0A), u32 second sample count
/// (+0x0C; for codec 0x02 this is the true length), u16 repeated loop start (+0x16, 0xFFFF = none),
/// u16 first peak (+0x1A), u8 codec (+0x1C), u8 channel count (+0x1D).</item>
/// </list>
/// </summary>
public sealed class AwcFormatInfo
{
    public int Size { get; private set; }
    public uint SampleCount { get; private set; }
    public uint LoopPoint { get; private set; }
    public ushort SampleRate { get; private set; }
    public short Headroom { get; private set; }
    public ushort LoopBegin { get; private set; }
    public ushort LoopEnd { get; private set; }
    public ushort PlayEnd { get; private set; }
    public byte PlayBegin { get; private set; }

    /// <summary>Second sample count at +0x0C in the 32-byte form (null in 20/24-byte forms).</summary>
    public uint? Samples2 { get; private set; }

    /// <summary>Repeated loop start at +0x16 in the 32-byte form (0xFFFF = none).</summary>
    public ushort? LoopStartShort { get; private set; }

    /// <summary>First peak value at +0x1A in the 32-byte form.</summary>
    public ushort? FirstPeak { get; private set; }

    /// <summary>Resolved codec id (Opus = 0x0B when the 0x00-means-Opus convention applied).</summary>
    public byte Codec { get; private set; }

    /// <summary>Channel count from the 32-byte form (0x1D); 0 when the form does not carry it.</summary>
    public byte Channels { get; private set; }

    /// <summary>Peak of the 24-byte form (0x14); null when the form does not carry it.</summary>
    public uint? Peak { get; private set; }

    /// <summary>True when a codec byte was present (0x1C of the 32-byte form, else 0x13).</summary>
    public bool HasCodecByte { get; private set; }

    public static AwcFormatInfo Parse(ReadOnlySpan<byte> d)
    {
        var f = new AwcFormatInfo { Size = d.Length };
        if (d.Length >= 4) f.SampleCount = BinaryPrimitives.ReadUInt32LittleEndian(d);
        if (d.Length >= 8) f.LoopPoint = BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
        if (d.Length >= 10) f.SampleRate = BinaryPrimitives.ReadUInt16LittleEndian(d[8..]);
        if (d.Length >= 12) f.Headroom = BinaryPrimitives.ReadInt16LittleEndian(d[10..]);

        if (d.Length >= 0x20)
        {
            // 32-byte GTA VI form (vicerpf/FORMAT.txt): +0x0C is a u32 sample count (NOT LoopBegin/LoopEnd),
            // +0x16 repeats the loop start as u16 (0xFFFF = none), +0x1A is the first peak,
            // +0x1C is the codec id, and +0x1D is the channel count.
            f.Samples2 = BinaryPrimitives.ReadUInt32LittleEndian(d[0x0C..]);
            f.LoopStartShort = BinaryPrimitives.ReadUInt16LittleEndian(d[0x16..]);
            f.FirstPeak = BinaryPrimitives.ReadUInt16LittleEndian(d[0x1A..]);
            f.Codec = d[0x1C];
            f.Channels = d[0x1D];
            f.HasCodecByte = true;
        }
        else
        {
            // 20/24-byte forms: GTA V loop/play fields and u8 codec at 0x13 (0x00 means Opus).
            if (d.Length >= 14) f.LoopBegin = BinaryPrimitives.ReadUInt16LittleEndian(d[12..]);
            if (d.Length >= 16) f.LoopEnd = BinaryPrimitives.ReadUInt16LittleEndian(d[14..]);
            if (d.Length >= 18) f.PlayEnd = BinaryPrimitives.ReadUInt16LittleEndian(d[16..]);
            if (d.Length >= 19) f.PlayBegin = d[18];

            if (d.Length >= 0x14)
            {
                f.Codec = d[0x13] == 0 ? RageConstants.OpusCodecId : d[0x13];
                f.HasCodecByte = true;
            }
            else
            {
                f.Codec = RageConstants.OpusCodecId;
            }

            if (d.Length >= 0x18)
            {
                f.Peak = BinaryPrimitives.ReadUInt32LittleEndian(d[0x14..]);
            }
        }

        return f;
    }
}

/// <summary>
/// One <c>0xBD</c> marker record: u32 name hash (joaat of the lowercase cue name), f32 value,
/// u32 sample offset in 48 kHz frames, u32 0. For <c>trackid</c> the value is the song id stored
/// as a float; region cues carry <c>joaat("start")</c> / <c>joaat("end")</c> in the value field,
/// in start/end pairs.
/// </summary>
public sealed record AwcMarker(uint NameHash, string? Name, float Value, uint SampleOffset) : AudioMarker(NameHash, Name, Value, SampleOffset)
{
    public static readonly uint TrackIdHash = Joaat.Hash("trackid"); // 0xA6D93246
    public static readonly uint BeatHash = Joaat.Hash("beat");       // 0xE89AE78C
    public static readonly uint IntroHash = Joaat.Hash("intro");     // 0xDA8F5F53
    public static readonly uint OutroHash = Joaat.Hash("outro");     // 0x5D40B28D
    public static readonly uint DjHash = Joaat.Hash("dj");           // 0x08DBA0F8

    /// <summary>Region pairing discriminators carried in the value field.</summary>
    public static readonly uint RegionStartValue = Joaat.Hash("start"); // 0x84DC271F
    public static readonly uint RegionEndValue = Joaat.Hash("end");     // 0xB0C485D7

    public static string? KnownName(uint nameHash) => nameHash switch
    {
        _ when nameHash == TrackIdHash => "trackid",
        _ when nameHash == BeatHash => "beat",
        _ when nameHash == IntroHash => "intro",
        _ when nameHash == OutroHash => "outro",
        _ when nameHash == DjHash => "dj",
        _ => null,
    };

    /// <summary>True when this marker opens a region (value = joaat("start")).</summary>
    public bool IsRegionStart => BitConverter.SingleToUInt32Bits(Value) == RegionStartValue;

    /// <summary>True when this marker closes a region (value = joaat("end")).</summary>
    public bool IsRegionEnd => BitConverter.SingleToUInt32Bits(Value) == RegionEndValue;
}

/// <summary>
/// Shared parser for the <c>0xBD</c> marker table (16-byte records): all markers with their known
/// names, the paired regions, and the trackid cues the container-level API exposes.
/// </summary>
public static class AwcMarkerTable
{
    public static (List<AwcMarker> Markers, List<(uint StartSample, uint EndSample)> Regions, List<AwcCue> Cues, int? TrackId) Parse(
        ReadOnlySpan<byte> data)
    {
        var markers = new List<AwcMarker>();
        var trackIds = new List<AwcCue>();
        for (int i = 0; i <= data.Length - 16; i += 16)
        {
            uint nameHash = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            float val = BitConverter.Int32BitsToSingle((int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4)));
            uint ts = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 8, 4));
            markers.Add(new AwcMarker(nameHash, AwcMarker.KnownName(nameHash), val, ts));

            if (nameHash == RageConstants.TrackIdEventHash && !float.IsNaN(val) && val >= 0 && val < 1e7f)
            {
                trackIds.Add(new AwcCue(ts / 48000.0, (int)Math.Round(val)));
            }
        }

        // Region pairing: a start marker opens a region, the next end marker closes it.
        var regions = new List<(uint, uint)>();
        uint? openStart = null;
        foreach (var marker in markers)
        {
            if (marker.IsRegionStart)
            {
                openStart = marker.SampleOffset;
            }
            else if (marker.IsRegionEnd && openStart is { } start)
            {
                regions.Add((start, marker.SampleOffset));
                openStart = null;
            }
        }

        int? trackId = trackIds.Count == 1 ? trackIds[0].TrackId : null;
        return (markers, regions, trackIds.Count >= 2 ? trackIds : [], trackId);
    }
}

/// <summary>Payload decoders and tag names for individual AWC chunks.</summary>
public static class AwcChunkData
{
    /// <summary>Human-readable name for a documented AWC chunk tag byte (SparkIV <c>AwcChunkType</c> + spec).</summary>
    public static string TagName(byte tag) => tag switch
    {
        0x2B => "Gesture",
        0x36 => "Peak",
        0x48 => "StreamFormat",
        0x55 => "Data",
        0x5A => "GranularGrains",
        0x5C => "Animation",
        0x68 => "Midi",
        0x76 => "Format",
        0xA3 => "SeekTable",
        0xB2 => "Metadata",
        0xBD => "Markers",
        0xD9 => "GranularLoops",
        0xFA => "Format",
        _ => string.Empty,
    };

    /// <summary>
    /// Parses a <c>0xA3</c> seek_table payload: u32 entry count followed by u32 sample positions.
    /// Returns null when the payload is too small or the count exceeds the payload.
    /// </summary>
    public static uint[]? ParseSeekTable(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
        {
            return null;
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count > (data.Length - 4) / 4u)
        {
            return null;
        }

        var table = new uint[count];
        for (int i = 0; i < count; i++)
        {
            table[i] = BinaryPrimitives.ReadUInt32LittleEndian(data[(4 + 4 * i)..]);
        }

        return table;
    }
}
