using System.Buffers.Binary;
using Awc.Core.Audio;
using Awc.Plugin.Rage.Containers;
using Awc.Audio;

namespace Awc.Plugin.Rage.Audio;

/// <summary>
/// Reads raw 2048-byte-framed (<c>UNIT = 0x800</c>) Opus bank streams used by Interactive Score clips
/// (<c>score.json</c> <c>parts[].clips[]</c>), matching <c>extractor/awc_score.py::_write_stream</c>.
/// Each 2048-byte unit contains packed <c>&lt;uint16 len&gt; + &lt;opus packet&gt;</c> records until <c>len == 0</c>.
/// When the declared frame count of the stream is known (<paramref name="frameBudget"/>), the shared
/// budget rule keeps the packet that reaches or crosses it and drops later packets, so the source
/// ends exactly at the declared length instead of running into the next clip's packets.
/// </summary>
public sealed class RawBankOpusPacketSource : IAwcOpusPacketSource
{
    public const int UnitSize = 0x800;

    private readonly byte[] _data;
    private readonly OpusPacketInfo[] _index;
    private readonly int[] _offsets;
    private readonly int[] _lengths;
    private readonly long _frameBudget;

    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public int SourceChannels { get; }
    public short OutputGainQ78 { get; }
    public int PreSkipSamples => 312;
    public int PacketCount => _index.Length;
    public long TotalPcmFrames { get; }

    public RawBankOpusPacketSource(
        string archivePath,
        long position,
        long size,
        int channels = 2,
        short headroom = 0,
        bool applyHeadroom = true,
        long? frameBudget = null)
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

        if (frameBudget is { } budget && budget >= 0 && indexList.Count > 0)
        {
            _frameBudget = budget;
            // The shared budget rule: keep the packet that reaches or crosses the declared length
            // (pre-skip included), drop the packets behind it.
            var refs = new AwcPacketRef[indexList.Count];
            for (int i = 0; i < indexList.Count; i++)
            {
                refs[i] = new AwcPacketRef(offList[i], lenList[i], indexList[i].FrameSamples);
            }

            long rawBudget = Math.Min(long.MaxValue, budget + PreSkipSamples) * SourceChannels;
            var (_, end, _) = AwcBlockReader.TrimBlockPackets(
                _data.AsSpan(), refs, (uint)Math.Min(uint.MaxValue, rawBudget), skipSamples: 0,
                SourceChannels, new AwcSubStreamState());
            if (end < indexList.Count)
            {
                indexList.RemoveRange(end, indexList.Count - end);
                offList.RemoveRange(end, offList.Count - end);
                lenList.RemoveRange(end, lenList.Count - end);
            }
        }
        else
        {
            _frameBudget = 0;
        }

        _index = indexList.ToArray();
        _offsets = offList.ToArray();
        _lengths = lenList.ToArray();
        TotalPcmFrames = Math.Max(0, _index.Length > 0
            ? _index[^1].SampleStart + _index[^1].FrameSamples - PreSkipSamples
            : 0);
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
        long frames = _frameBudget;
        using var writer = new OggOpusWriter(outputPath, 0x5343, SampleRate, tags, outputGain: OutputGainQ78);
        if (frames > 0)
        {
            writer.FinalGranule = PreSkipSamples + frames; // trim to the declared stream length
        }

        for (int i = 0; i < _index.Length; i++)
        {
            writer.Add(_data.AsSpan(_offsets[i], _lengths[i]).ToArray());
        }
    }

    public void Dispose() { }
}
