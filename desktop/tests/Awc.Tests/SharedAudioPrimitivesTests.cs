using System.Buffers.Binary;
using System.Text;
using Awc.Audio;
using Awc.Core.Audio;
using Awc.Core.Games;
using Xunit;

namespace Awc.Tests;

public sealed class SharedAudioPrimitivesTests
{
    private sealed record StubEntry(
        string Name,
        AudioCodec Codec,
        int SampleRate,
        int Channels,
        AudioStreamFormat StreamFormat) : IAudioEntry
    {
        public uint Id => 0;
        public string CodecName => Codec.ToString();
        public uint HeaderSamples => 0;
        public short Headroom => 0;
        public uint? Peak => null;
        public double EstimatedSeconds => 0;
        public IReadOnlyList<AudioRawChunk> RawChunks => [];
        public AudioLoopInfo Loop => default;
    }

    [Fact]
    public void WavFormat_WritesValidPcm16AndFloat32Headers()
    {
        Span<byte> pcm = stackalloc byte[44];
        WavFormat.WriteHeader(pcm, WavFormat.FormatPcm, 2, 48000, 16, 4, 100);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(pcm[0..4]));
        Assert.Equal(136u, BinaryPrimitives.ReadUInt32LittleEndian(pcm[4..8]));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(pcm[8..12]));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(pcm[16..20]));
        Assert.Equal(WavFormat.FormatPcm, BinaryPrimitives.ReadInt16LittleEndian(pcm[20..22]));
        Assert.Equal(100u, BinaryPrimitives.ReadUInt32LittleEndian(pcm[40..44]));

        Span<byte> f32 = stackalloc byte[46];
        WavFormat.WriteHeader(f32, WavFormat.FormatIeeeFloat, 2, 48000, 32, 8, 200);
        Assert.Equal(238u, BinaryPrimitives.ReadUInt32LittleEndian(f32[4..8]));
        Assert.Equal(18u, BinaryPrimitives.ReadUInt32LittleEndian(f32[16..20]));
        Assert.Equal(WavFormat.FormatIeeeFloat, BinaryPrimitives.ReadInt16LittleEndian(f32[20..22]));
        Assert.Equal(200u, BinaryPrimitives.ReadUInt32LittleEndian(f32[42..46]));
    }

    [Fact]
    public void WavFormat_WritesValidMsAdpcmAndXwmaHeaders()
    {
        var adpcm = new byte[WavFormat.MsAdpcmHeaderSize];
        WavFormat.WriteMsAdpcmHeader(adpcm, 2, 44100, 22100, 512, 4, 500, 1024);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(adpcm.AsSpan(0, 4)));
        Assert.Equal(1094u, BinaryPrimitives.ReadUInt32LittleEndian(adpcm.AsSpan(4, 4)));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(adpcm.AsSpan(8, 4)));
        Assert.Equal(50u, BinaryPrimitives.ReadUInt32LittleEndian(adpcm.AsSpan(16, 4)));
        Assert.Equal(WavFormat.FormatMsAdpcm, BinaryPrimitives.ReadInt16LittleEndian(adpcm.AsSpan(20, 2)));
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(adpcm.AsSpan(36, 2)));
        Assert.Equal(500, BinaryPrimitives.ReadUInt16LittleEndian(adpcm.AsSpan(38, 2)));
        Assert.Equal(7, BinaryPrimitives.ReadUInt16LittleEndian(adpcm.AsSpan(40, 2)));
        Assert.Equal(256, BinaryPrimitives.ReadInt16LittleEndian(adpcm.AsSpan(42, 2)));
        Assert.Equal(-232, BinaryPrimitives.ReadInt16LittleEndian(adpcm.AsSpan(68, 2)));
        Assert.Equal("data", Encoding.ASCII.GetString(adpcm.AsSpan(70, 4)));
        Assert.Equal(1024u, BinaryPrimitives.ReadUInt32LittleEndian(adpcm.AsSpan(74, 4)));

        var xwma = new byte[WavFormat.XwmaHeaderSize];
        WavFormat.WriteXwmaHeader(xwma, 2, 48000, 16000, 1487, 16, 512);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(xwma.AsSpan(0, 4)));
        Assert.Equal(550u, BinaryPrimitives.ReadUInt32LittleEndian(xwma.AsSpan(4, 4)));
        Assert.Equal("XWMA", Encoding.ASCII.GetString(xwma.AsSpan(8, 4)));
        Assert.Equal(18u, BinaryPrimitives.ReadUInt32LittleEndian(xwma.AsSpan(16, 4)));
        Assert.Equal(WavFormat.FormatWmaV2, BinaryPrimitives.ReadInt16LittleEndian(xwma.AsSpan(20, 2)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(xwma.AsSpan(36, 2)));
        Assert.Equal("data", Encoding.ASCII.GetString(xwma.AsSpan(38, 4)));
        Assert.Equal(512u, BinaryPrimitives.ReadUInt32LittleEndian(xwma.AsSpan(42, 4)));
    }

    [Fact]
    public void BuildWrappedContainer_WrapsPayloadForAllSupportedCodecs()
    {
        byte[] payload = [1, 2, 3, 4];
        var entry = new StubEntry("test", AudioCodec.Xwma, 48000, 2, new AudioStreamFormat(16, 1487, 0, 16000));
        byte[] wrapped = AwcPcmExporter.BuildWrappedContainer(AudioCodec.Xwma, entry, payload);
        Assert.Equal(WavFormat.XwmaHeaderSize + payload.Length, wrapped.Length);
        Assert.Equal("XWMA", Encoding.ASCII.GetString(wrapped.AsSpan(8, 4)));
        Assert.Equal(payload, wrapped[WavFormat.XwmaHeaderSize..]);
    }

    [Fact]
    public void OggOpusWriter_WritesCustomAndDefaultVendor()
    {
        byte[] packet = [0xFC, 0x00, 0x00]; // valid stereo 20ms SILK/CELT TOC byte

        using var defaultMs = new MemoryStream();
        using (var w = new OggOpusWriter(defaultMs, serial: 1, leaveOpen: true))
        {
            w.Add(packet);
        }
        Assert.Contains("AWCTool", Encoding.UTF8.GetString(defaultMs.ToArray()));

        using var customMs = new MemoryStream();
        using (var w = new OggOpusWriter(customMs, serial: 1, leaveOpen: true, vendor: "Warframe"))
        {
            w.Add(packet);
        }
        Assert.Contains("Warframe", Encoding.UTF8.GetString(customMs.ToArray()));
    }

    [Fact]
    public void AwcCodecSupport_IncludesNeedsOodle()
    {
        Assert.NotEqual(AwcCodecSupport.NeedsFfmpeg, AwcCodecSupport.NeedsOodle);
        Assert.NotEqual(AwcCodecSupport.Unsupported, AwcCodecSupport.NeedsOodle);
    }
}
