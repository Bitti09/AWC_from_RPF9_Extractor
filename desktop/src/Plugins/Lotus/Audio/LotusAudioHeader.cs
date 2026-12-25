using System.Buffers.Binary;
using System.Text;
using Awc.Core.Games;

namespace Awc.Plugin.Lotus.Audio;

public enum LotusAudioKind : uint
{
    Audio135 = 0x87,
    Audio139 = 0x8B,
}

public enum LotusAudioFormat : uint
{
    Pcm = 0x00,
    Adpcm = 0x05,
    Opus = 0x07,
    Xwma = 0xFFFF, // Promoted when PCM has block_align > 16
}

public sealed record LotusRawAudioHeader(
    byte[] Hash,
    uint MergedFileCount,
    IReadOnlyList<string> FilePaths,
    string Arguments,
    uint FileType,
    uint FormatTag,
    uint SamplesPerSecond,
    byte BitsPerSample,
    byte Channels,
    uint AverageBytesPerSecond,
    ushort BlockAlign,
    ushort SamplesPerBlock,
    uint Size)
{
    public static LotusRawAudioHeader Parse(ReadOnlySpan<byte> data)
    {
        EnsureBounds(data, 0, 20);
        byte[] hash = data[0..16].ToArray();
        uint mergedCount = BinaryPrimitives.ReadUInt32LittleEndian(data[16..20]);

        int offset = 20;
        var paths = new List<string>((int)Math.Min(mergedCount, 256));
        for (uint i = 0; i < mergedCount; i++)
        {
            EnsureBounds(data, offset, 4);
            int pathLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
            EnsureBounds(data, offset + 4, pathLen);
            paths.Add(Encoding.UTF8.GetString(data.Slice(offset + 4, pathLen)));
            offset += 4 + pathLen;
        }

        EnsureBounds(data, offset, 4);
        int argLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)));
        offset += 4;
        EnsureBounds(data, offset, argLen);
        string args = Encoding.UTF8.GetString(data.Slice(offset, argLen));
        offset += argLen;
        if (argLen > 0)
        {
            EnsureBounds(data, offset, 1);
            offset += 1;
        }

        EnsureBounds(data, offset, 12);
        uint fileType = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        uint formatTag = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
        offset += 12; // skip unknown1

        int unknown2Len = fileType == (uint)LotusAudioKind.Audio135 ? 28 : 24;
        EnsureBounds(data, offset, unknown2Len);
        offset += unknown2Len;

        EnsureBounds(data, offset, 4);
        uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;

        EnsureBounds(data, offset, 2);
        byte bits = data[offset];
        byte channels = data[offset + 1];
        offset += 2;

        EnsureBounds(data, offset, 12);
        uint avgBytes = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
        ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 8, 2));
        ushort samplesPerBlock = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 10, 2));
        offset += 12;

        EnsureBounds(data, offset, 16);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 12, 4));

        return new LotusRawAudioHeader(
            hash, mergedCount, paths, args, fileType, formatTag,
            sampleRate, bits, channels, avgBytes, blockAlign, samplesPerBlock, size);
    }

    public static bool IsSupportedAudioKind(uint fileType) =>
        fileType is (uint)LotusAudioKind.Audio135 or (uint)LotusAudioKind.Audio139;

    private static void EnsureBounds(ReadOnlySpan<byte> data, int offset, int len)
    {
        if (offset < 0 || len < 0 || offset + len > data.Length)
        {
            throw new InvalidDataException($"Lotus audio header truncated at offset {offset} (need {len}, have {data.Length}).");
        }
    }
}

public static class LotusCodecMap
{
    public static LotusAudioFormat ParseFormat(uint rawTag, ushort blockAlign)
    {
        LotusAudioFormat fmt = rawTag switch
        {
            0x00 or 0x01 => LotusAudioFormat.Pcm,
            0x05 => LotusAudioFormat.Adpcm,
            0x07 => LotusAudioFormat.Opus,
            _ => throw new NotSupportedException($"Unknown Lotus audio format tag 0x{rawTag:X}."),
        };

        if (fmt == LotusAudioFormat.Pcm && blockAlign > 16)
        {
            return LotusAudioFormat.Xwma;
        }

        return fmt;
    }

    public static AudioCodec ToAudioCodec(LotusAudioFormat format, byte bitsPerSample) => format switch
    {
        LotusAudioFormat.Pcm => bitsPerSample >= 32 ? AudioCodec.PcmFloat32 : AudioCodec.Pcm16,
        LotusAudioFormat.Adpcm => AudioCodec.MsAdpcm,
        LotusAudioFormat.Opus => AudioCodec.Opus,
        LotusAudioFormat.Xwma => AudioCodec.Xwma,
        _ => AudioCodec.Unknown,
    };
}

/// <summary>
/// Parsed Warframe/Soulframe audio header mapped onto neutral <see cref="IAudioEntry"/>.
/// Container export reuses shared <c>Awc.Audio.WavFormat</c>, <c>AwcPcmExporter</c>, and
/// <c>OggOpusWriter</c> — zero duplicated RIFF or Ogg writers.
/// </summary>
public sealed class LotusAudioHeader : IAudioEntry
{
    public LotusRawAudioHeader Raw { get; }
    public LotusAudioFormat Format { get; }
    public string Name { get; }
    public string GroupPath { get; }
    public uint Id { get; }
    public AudioCodec Codec { get; }
    public string CodecName => Format switch
    {
        LotusAudioFormat.Pcm => Raw.BitsPerSample >= 32 ? "PCM32" : "PCM16",
        LotusAudioFormat.Adpcm => "MS-ADPCM",
        LotusAudioFormat.Opus => "Opus",
        LotusAudioFormat.Xwma => "xWMA",
        _ => "Unknown",
    };
    public int SampleRate => (int)Raw.SamplesPerSecond;
    public int Channels => Math.Max(1, (int)Raw.Channels);
    public uint HeaderSamples => 0;
    public short Headroom => 0;
    public uint? Peak => null;
    public double EstimatedSeconds => Raw.AverageBytesPerSecond > 0
        ? Raw.Size / (double)Raw.AverageBytesPerSecond
        : 0.0;
    public IReadOnlyList<AudioRawChunk> RawChunks => [];
    public AudioLoopInfo Loop => default;
    public bool RequiresOodle { get; set; }
    public AudioStreamFormat StreamFormat => new(
        Raw.BitsPerSample,
        Raw.BlockAlign,
        Raw.SamplesPerBlock,
        Raw.AverageBytesPerSecond);

    public LotusAudioHeader(string nodePath, LotusRawAudioHeader raw)
    {
        Raw = raw;
        Name = nodePath;
        int lastSlash = nodePath.LastIndexOf('/');
        GroupPath = lastSlash > 0 ? nodePath[..lastSlash].TrimStart('/') : string.Empty;
        Id = BinaryPrimitives.ReadUInt32LittleEndian(raw.Hash.AsSpan(0, 4));
        Format = LotusCodecMap.ParseFormat(raw.FormatTag, raw.BlockAlign);
        Codec = LotusCodecMap.ToAudioCodec(Format, raw.BitsPerSample);
    }

    public static LotusAudioHeader Parse(string nodePath, ReadOnlySpan<byte> headerBytes) =>
        new(nodePath, LotusRawAudioHeader.Parse(headerBytes));
}

/// <summary>Placeholder entry emitted when a header node requires an unavailable Oodle library.</summary>
public sealed class LotusUnavailableEntry : IAudioEntry
{
    public string Name { get; }
    public string GroupPath { get; }
    public uint Id => 0;
    public AudioCodec Codec => AudioCodec.Unknown;
    public string CodecName => "Oodle";
    public int SampleRate => 0;
    public int Channels => 0;
    public uint HeaderSamples => 0;
    public short Headroom => 0;
    public uint? Peak => null;
    public double EstimatedSeconds => 0.0;
    public IReadOnlyList<AudioRawChunk> RawChunks => [];
    public AudioLoopInfo Loop => default;
    public bool RequiresOodle => true;

    public LotusUnavailableEntry(string nodePath)
    {
        Name = nodePath;
        int lastSlash = nodePath.LastIndexOf('/');
        GroupPath = lastSlash > 0 ? nodePath[..lastSlash].TrimStart('/') : string.Empty;
    }
}
