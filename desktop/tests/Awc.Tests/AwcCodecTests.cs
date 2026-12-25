using System.Buffers.Binary;
using System.Text;
using Awc.Audio;
using Awc.Core.Games;
using Awc.Plugin.Rage.Containers;
using Xunit;
using Awc.Plugin.Rage;

namespace Awc.Tests;

/// <summary>
/// Synthetic-fixture tests for the codec layer (plan 3b / 7.2): the 0x76-based bank reader, the
/// native PCM16 / Float32 providers, lossless WAV export, and the XMA2 wrapper + support states.
/// FFmpeg is not present on the test machine, so XMA2 tests cover the wrapper and the
/// "needs FFmpeg" state, not a real decode.
/// </summary>
public sealed class AwcCodecTests
{
    /// <summary>A 0x76-based sound bank: sequential chunks (speech layout), one stream.</summary>
    private static byte[] BuildBank(
        byte codec,
        byte channels,
        ushort rate,
        uint samples,
        byte[] data,
        short headroom = 0,
        int formatSize = 32)
    {
        var fmt = new byte[formatSize];
        BinaryPrimitives.WriteUInt32LittleEndian(fmt, samples);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(8), rate);
        BinaryPrimitives.WriteInt16LittleEndian(fmt.AsSpan(10), headroom);
        if (formatSize >= 32)
        {
            fmt[0x1C] = codec;
            fmt[0x1D] = channels;
        }
        else if (formatSize >= 20)
        {
            fmt[0x13] = codec == Awc.Plugin.Rage.RageConstants.OpusCodecId ? (byte)0 : codec;
        }

        int headSize = 0x10 + 4 + 8 * 2; // header + id word + two tags
        int at = headSize;
        int fmtOff = at;
        at += fmt.Length;
        int dataOff = at;
        var head = new byte[headSize];
        "ADAT"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), 0x0002);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)headSize);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x10), (2u << 29) | 0x00BEEF);
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x14), (0x76UL << 56) | ((ulong)fmt.Length << 28) | (uint)fmtOff);
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x1C), (0x55UL << 56) | ((ulong)data.Length << 28) | (uint)dataOff);

        var all = new byte[at + data.Length];
        head.CopyTo(all, 0);
        fmt.CopyTo(all, fmtOff);
        data.CopyTo(all, dataOff);
        return all;
    }

    private static string WriteTemp(byte[] data)
    {
        string path = Path.Combine(Path.GetTempPath(), $"awc_codec_{Guid.NewGuid():N}.awc");
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public void AwcBankFile_ParsesFormatChunk_AllForms()
    {
        // 32-byte form: codec 5 (XMA2), mono, 32 kHz — the shape of the 1,818 XMA2 streams.
        string p32 = WriteTemp(BuildBank(0x05, 1, 32000, 160000, [1, 2, 3, 4], headroom: -300));
        try
        {
            var bank = new AwcBankFile(p32);
            var st = Assert.Single(bank.Streams);
            Assert.Equal(0x05, st.Codec);
            Assert.Equal("XMA2", st.CodecName);
            Assert.Equal(32000, st.SampleRate);
            Assert.Equal(1, st.OpusChannels);
            Assert.Equal(1, st.DeclaredChannels);
            Assert.Equal(160000u, st.HeaderSamples);
            Assert.Equal((short)-300, st.Headroom);
            Assert.Equal(5.0, st.EstimatedSeconds, 6);
            Assert.Equal(68, bank.Data[0].Offset);
            Assert.Equal(4, bank.Data[0].Size);
        }
        finally
        {
            File.Delete(p32);
        }

        // 24-byte form: peak present, codec byte 0x13 == 0 means Opus.
        string p24 = WriteTemp(BuildBank(0x0B, 1, 48000, 48000, [1, 2], formatSize: 24));
        try
        {
            var bank = new AwcBankFile(p24);
            var st = Assert.Single(bank.Streams);
            Assert.Equal(Awc.Plugin.Rage.RageConstants.OpusCodecId, st.Codec);
            Assert.Equal(48000, st.SampleRate);
        }
        finally
        {
            File.Delete(p24);
        }
    }

    [Fact]
    public void Pcm16Provider_IsBitExact_AndUpmixes()
    {
        // Mono PCM16 source at 48 kHz: even samples must come through unchanged, doubled to stereo.
        short s0 = 12345, s1 = -5432;
        var raw = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(0), s0);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(2), s1);
        using var prov = new PcmStreamDataProvider(raw, PcmSampleFormat.S16Le, 48000, 1);

        Assert.Equal(8, prov.Length); // four mono source frames → four stereo frames
        var buf = new float[64];
        int got = prov.ReadBytes(buf);
        Assert.Equal(8, got);
        Assert.Equal(s0 / 32768f, buf[0], 6);
        Assert.Equal(s0 / 32768f, buf[1], 6);
        Assert.Equal(s1 / 32768f, buf[2], 6);
        Assert.Equal(s1 / 32768f, buf[3], 6);
        Assert.Equal(0f, buf[4], 6); // the zero-padded tail stays silent
        Assert.Equal(0f, buf[5], 6);

        // Stereo passthrough keeps the exact sample values (no resample at 48 kHz).
        var rawStereo = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(rawStereo.AsSpan(0), s0);
        BinaryPrimitives.WriteInt16LittleEndian(rawStereo.AsSpan(2), s1);
        BinaryPrimitives.WriteInt16LittleEndian(rawStereo.AsSpan(4), s1);
        BinaryPrimitives.WriteInt16LittleEndian(rawStereo.AsSpan(6), s0);
        using var prov2 = new PcmStreamDataProvider(rawStereo, PcmSampleFormat.S16Le, 48000, 2);
        var buf2 = new float[64];
        Assert.Equal(4, prov2.ReadBytes(buf2));
        Assert.Equal(s0 / 32768f, buf2[0], 6);
        Assert.Equal(s1 / 32768f, buf2[1], 6);
        Assert.Equal(s1 / 32768f, buf2[2], 6);
        Assert.Equal(s0 / 32768f, buf2[3], 6);
    }

    [Fact]
    public void Pcm32FloatProvider_ResamplesTo48k()
    {
        // 24 kHz mono float source → 48 kHz stereo output, double the frames.
        var raw = new byte[4 * 48];
        for (int i = 0; i < 48; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(4 * i), i / 48f);
        }

        using var prov = new PcmStreamDataProvider(raw, PcmSampleFormat.F32Le, 24000, 1);
        Assert.Equal(96 * 2, prov.Length);
        var buf = new float[192];
        int got = prov.ReadBytes(buf);
        Assert.Equal(192, got);
        Assert.True(buf[0] is >= -0.01f and <= 0.06f); // starts near 0
        Assert.True(buf[190] is >= 0.93f and <= 1.01f); // ends near 1
    }

    [Fact]
    public void LosslessWav_PCM16_And_Float32_KeepTheSampleBytes()
    {
        // PCM16 mono: the WAV data chunk holds the source bytes 1:1.
        short s0 = 12345, s1 = -5432;
        var raw = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(0), s0);
        BinaryPrimitives.WriteInt16LittleEndian(raw.AsSpan(2), s1);
        string dst = Path.Combine(Path.GetTempPath(), $"awc_wav16_{Guid.NewGuid():N}.wav");
        try
        {
            double seconds = AwcPcmExporter.WriteLosslessWav(dst, raw, PcmSampleFormat.S16Le, 1, 48000,
                new Dictionary<string, string> { ["TITLE"] = "T" });
            Assert.Equal(2.0 / 48000.0, seconds, 8);

            var bytes = File.ReadAllBytes(dst);
            Assert.Equal("RIFF"u8, bytes.AsSpan(0, 4).ToArray());
            Assert.Equal((short)1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(20, 2))); // PCM
            Assert.Equal((short)1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22, 2))); // mono
            int dataAt = IndexOfData(bytes);
            Assert.True(dataAt > 0);
            Assert.Equal(raw, bytes.Skip(dataAt).Take(raw.Length).ToArray());
            // The LIST/INFO chunk carries the title after the data chunk.
            Assert.Contains("INAM"u8, bytes);
        }
        finally
        {
            File.Delete(dst);
        }

        // Float32 stereo: data chunk bit-exact.
        var rawF = new byte[] { 0, 0, 0x80, 0x3F, 0, 0, 0, 0xBF, 0, 0, 0x80, 0x3F, 0, 0, 0, 0xBF };
        string dstF = Path.Combine(Path.GetTempPath(), $"awc_wavf32_{Guid.NewGuid():N}.wav");
        try
        {
            AwcPcmExporter.WriteLosslessWav(dstF, rawF, PcmSampleFormat.F32Le, 2, 48000);
            var bytesF = File.ReadAllBytes(dstF);
            Assert.Equal((short)3, BinaryPrimitives.ReadInt16LittleEndian(bytesF.AsSpan(20, 2))); // IEEE float
            int dataAt = IndexOfData(bytesF);
            Assert.Equal(rawF, bytesF.Skip(dataAt).Take(rawF.Length).ToArray());
        }
        finally
        {
            File.Delete(dstF);
        }
    }

    private static int IndexOfData(byte[] wav)
    {
        for (int i = 12; i + 4 <= wav.Length; i++)
        {
            if (wav.AsSpan(i, 4).SequenceEqual("data"u8))
            {
                return i + 8;
            }
        }

        return -1;
    }

    [Fact]
    public void Xma2Wrapper_HasTheDocumentedStructure()
    {
        var payload = new byte[4096];
        var riff = Xma2Decoder.BuildRiffXma2(payload, channels: 1, sampleRate: 32000, sampleCount: 160000);

        Assert.Equal("RIFF"u8, riff.AsSpan(0, 4).ToArray());
        Assert.Equal((uint)(4 + (8 + 52) + (8 + payload.Length)), BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(4)));
        Assert.Equal("WAVE"u8, riff.AsSpan(8, 4).ToArray());
        Assert.Equal("fmt "u8, riff.AsSpan(12, 4).ToArray());
        Assert.Equal(52u, BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(16)));
        Assert.Equal(Xma2Decoder.Xma2FormatTag, BinaryPrimitives.ReadUInt16LittleEndian(riff.AsSpan(20)));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(riff.AsSpan(22)));     // mono
        Assert.Equal(32000u, BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(24)));        // 32 kHz
        Assert.Equal(Xma2Decoder.XmaBlockAlign, BinaryPrimitives.ReadUInt16LittleEndian(riff.AsSpan(32))); // 2048
        Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(riff.AsSpan(34)));     // wBitsPerSample
        Assert.Equal((ushort)34, BinaryPrimitives.ReadUInt16LittleEndian(riff.AsSpan(36)));    // cbSize
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(riff.AsSpan(38)));             // wNumStreams (u16)
        Assert.Equal(0x4u, BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(40)));          // mono mask at +2
        Assert.Equal(160000u, BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(44)));       // SamplesEncoded
        Assert.Equal("data"u8, riff.AsSpan(12 + 8 + 52, 4).ToArray());
        Assert.Equal(payload.Length, (int)BinaryPrimitives.ReadUInt32LittleEndian(riff.AsSpan(12 + 8 + 52 + 4)));
    }

    [Fact]
    public void CodecSupport_Matrix_MatchesPlan()
    {
        Assert.Equal(AwcCodecSupport.Supported, AwcCodecs.Support(AudioCodec.Pcm16));
        Assert.Equal(AwcCodecSupport.Supported, AwcCodecs.Support(AudioCodec.PcmFloat32));
        Assert.Equal(AwcCodecSupport.Supported, AwcCodecs.Support(AudioCodec.Opus));
        Assert.Equal(AwcCodecSupport.NeedsFfmpeg, AwcCodecs.Support(AudioCodec.Xma2, ffmpeg: null));
        Assert.Equal(AwcCodecSupport.Supported, AwcCodecs.Support(AudioCodec.Xma2, ffmpeg: "/usr/bin/ffmpeg"));
        Assert.Equal(AwcCodecSupport.Unsupported, AwcCodecs.Support(AudioCodec.ImaAdpcm));
        Assert.Null(AwcCodecs.PcmFormat(AudioCodec.Opus));
        Assert.Equal(PcmSampleFormat.S16Le, AwcCodecs.PcmFormat(AudioCodec.Pcm16));
        Assert.Equal(PcmSampleFormat.F32Le, AwcCodecs.PcmFormat(AudioCodec.PcmFloat32));
    }

    [Fact]
    public void Xma2Decode_ReportsNeedsFfmpeg_WhenFfmpegIsMissing()
    {
        // On machines WITH ffmpeg this test would exercise the decode path instead; the
        // needs-ffmpeg mapping is covered by CodecSupport_Matrix_MatchesPlan.
        if (FfmpegLocator.FindFfmpeg() is not null)
        {
            return;
        }

        string? cached = Xma2Decoder.DecodeToCachedFloat(
            Path.GetTempPath(), 0, 4, channels: 1, sampleRate: 32000, sampleCount: 0, rawData: [1, 2, 3, 4]);
        Assert.Null(cached);
    }

    [Fact]
    public void AwcBankFile_Probe_AcceptsBanks_RejectsGarbage()
    {
        string ok = WriteTemp(BuildBank(0x02, 2, 48000, 2, new byte[16]));
        try
        {
            using var fs = new FileStream(ok, FileMode.Open, FileAccess.Read);
            Assert.True(AwcBankFile.Probe(fs, 0, fs.Length, out long len));
            Assert.True(len > 4);
            fs.Seek(4, SeekOrigin.Begin);
            Assert.False(AwcBankFile.Probe(fs, 4, fs.Length - 4, out _));
        }
        finally
        {
            File.Delete(ok);
        }
    }

    [Fact]
    public void AwcScanner_ListsBankStreamsWithCodec()
    {
        string bank = WriteTemp(BuildBank(0x02, 2, 48000, 4, new byte[32]));
        try
        {
            var (items, total) = AwcScanner.ScanContainer(bank);
            Assert.Equal(1, total);
            var item = Assert.Single(items);
            Assert.Equal("bank", item.Kind);
            var st = Assert.Single(item.Streams);
            Assert.Equal(0x02, st.Codec);
            Assert.Equal(48000, st.SampleRate);
            Assert.Equal(2, st.Channels);
        }
        finally
        {
            File.Delete(bank);
        }
    }
}
