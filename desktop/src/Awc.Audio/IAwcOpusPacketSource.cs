namespace Awc.Audio;

/// <summary>
/// Indexed entry for a single Opus packet inside a stream, archive, or memory buffer.
/// </summary>
public readonly record struct OpusPacketInfo(long SampleStart, int FrameSamples);

/// <summary>
/// Random-access source of raw Opus packets (from AWC files inside RPF9, speech containers,
/// AWCPACK1 packs, Ogg Opus streams, or in-memory buffers) with zero temporary files.
/// </summary>
public interface IAwcOpusPacketSource : IDisposable
{
    int SourceChannels { get; }
    int SampleRate { get; }
    int PreSkipSamples { get; }
    short OutputGainQ78 { get; }
    int PacketCount { get; }
    long TotalPcmFrames { get; }
    bool HasPacket(int packetIndex) => packetIndex >= 0 && packetIndex < PacketCount;
    OpusPacketInfo GetPacketInfo(int packetIndex);
    int ReadPacket(int packetIndex, Span<byte> destination);
    int FindPacketIndexForFrame(long targetPcmFrame);
}
