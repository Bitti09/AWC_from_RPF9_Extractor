using Awc.Audio;
using Awc.Core;
using Awc.Core.Audio;

namespace Awc.Plugin.Lotus.Audio;

/// <summary>
/// Wraps Warframe's fixed <c>block_align</c>-byte Opus chunks as an <see cref="IAwcOpusPacketSource"/>
/// so shared <see cref="OggOpusWriter"/> and <see cref="AwcOpusDataProvider"/> handle Ogg framing,
/// real TOC-based granule math, and playback with zero duplicated Ogg/Opus code.
/// </summary>
public sealed class LotusOpusPacketSource : IAwcOpusPacketSource
{
    private readonly byte[] _data;
    private readonly int _packetSize;
    private readonly OpusPacketInfo[] _index;

    public int SourceChannels { get; }
    public int SampleRate { get; }
    public int PreSkipSamples => AwcConstants.OpusPreSkip;
    public short OutputGainQ78 => 0;
    public int PacketCount => _index.Length;
    public long TotalPcmFrames { get; }

    public LotusOpusPacketSource(byte[] rawPayload, int channels, int sampleRate, int blockAlign)
    {
        _data = rawPayload;
        SourceChannels = Math.Clamp(channels, 1, 2);
        SampleRate = sampleRate > 0 ? sampleRate : AwcConstants.OpusSampleRate;
        _packetSize = Math.Max(1, blockAlign);

        int count = rawPayload.Length / _packetSize;
        if (rawPayload.Length % _packetSize != 0) count++;
        _index = new OpusPacketInfo[count];

        long cursor = 0;
        for (int i = 0; i < count; i++)
        {
            int offset = i * _packetSize;
            int len = Math.Min(_packetSize, rawPayload.Length - offset);
            int samples = OggOpusWriter.OpusPacketSamples(rawPayload.AsSpan(offset, len));
            if (samples <= 0) samples = 960;
            _index[i] = new OpusPacketInfo(cursor, samples);
            cursor += samples;
        }

        TotalPcmFrames = cursor;
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex) => _index[packetIndex];

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        int offset = packetIndex * _packetSize;
        int len = Math.Min(_packetSize, _data.Length - offset);
        if (len <= 0 || len > destination.Length) return 0;
        _data.AsSpan(offset, len).CopyTo(destination);
        return len;
    }

    public int FindPacketIndexForFrame(long targetPcmFrame)
    {
        int lo = 0, hi = _index.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var info = _index[mid];
            if (targetPcmFrame < info.SampleStart) hi = mid - 1;
            else if (targetPcmFrame >= info.SampleStart + info.FrameSamples) lo = mid + 1;
            else return mid;
        }
        return Math.Clamp(lo, 0, Math.Max(0, _index.Length - 1));
    }

    public void Dispose() { }
}
