using Awc.Core.Audio;
using Awc.Plugin.Rage.Containers;
using Awc.Audio;

namespace Awc.Plugin.Rage.Audio;

/// <summary>
/// Reads raw Opus packets directly from a single clip inside an AWC speech container (<see cref="SpeechFile"/>)
/// inside <c>audio.rpf</c> with zero temporary files, applying its <c>0x76</c> headroom via OpusHead gain.
/// </summary>
public sealed class SpeechClipOpusPacketSource : IAwcOpusPacketSource
{
    private readonly List<byte[]> _packets;
    private readonly OpusPacketInfo[] _index;

    public int SourceChannels => 1;
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public int PreSkipSamples => AudioPipelineConfig.StandardOpusPreSkip;
    public short OutputGainQ78 { get; }
    public int PacketCount => _packets.Count;
    public long TotalPcmFrames { get; }

    public SpeechClipOpusPacketSource(string rpfPath, long speechBaseOffset, int streamIndex, bool applyHeadroom = true)
    {
        var speech = new SpeechFile(rpfPath, speechBaseOffset);
        if (streamIndex < 0 || streamIndex >= speech.Streams.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(streamIndex));
        }

        var st = speech.Streams[streamIndex];
        OutputGainQ78 = applyHeadroom ? OggOpusWriter.HeadroomToOpusGain(st.Headroom) : (short)0;
        _packets = speech.ReadPackets(streamIndex);
        _index = new OpusPacketInfo[_packets.Count];

        long cursor = 0;
        for (int i = 0; i < _packets.Count; i++)
        {
            int frames = OggOpusWriter.OpusPacketSamples(_packets[i]);
            _index[i] = new OpusPacketInfo(cursor, frames);
            cursor += frames;
        }
        TotalPcmFrames = Math.Max(0, cursor - PreSkipSamples);
    }

    public OpusPacketInfo GetPacketInfo(int packetIndex) => _index[packetIndex];

    public int ReadPacket(int packetIndex, Span<byte> destination)
    {
        var pkt = _packets[packetIndex];
        pkt.AsSpan().CopyTo(destination);
        return pkt.Length;
    }

    public int FindPacketIndexForFrame(long targetPcmFrame) =>
        PacketIndexSearch.Find(_index, targetPcmFrame + PreSkipSamples);

    public void Dispose() { }
}
