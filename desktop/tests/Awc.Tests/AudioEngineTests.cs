using System.Buffers.Binary;
using Awc.Audio;
using Concentus;
using Concentus.Enums;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using Xunit;
using Awc.Plugin.Rage.Audio;

namespace Awc.Tests;

public sealed class AudioEngineTests
{
    [Fact]
    public void ScoreLiveMixer_KeepsASectionWithoutAFollow()
    {
        var piece = new Awc.Plugin.Rage.Score.ScorePiece
        {
            Parts =
            [
                new Awc.Plugin.Rage.Score.ScorePart { Name = "A", DurationSeconds = 18, Bpm = 120, FollowIndex = 0 },
                new Awc.Plugin.Rage.Score.ScorePart { Name = "B", DurationSeconds = 18, Bpm = 120, FollowIndex = -1 },
            ],
        };
        using var mixer = new ScoreLiveMixer("unused.rpf", piece, outputChannels: 2);
        Assert.Equal(-1, mixer.NextPartIndex(0));  // self/no follow: the section stays
        Assert.Equal(-1, mixer.NextPartIndex(1));  // last part, loop off
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(8)]
    public void ScoreLiveMixer_ReadsTheConfiguredChannelCount(int channels)
    {
        var piece = new Awc.Plugin.Rage.Score.ScorePiece
        {
            Parts = [new Awc.Plugin.Rage.Score.ScorePart { Name = "silence", DurationSeconds = 1.0, Bpm = 120 }],
        };
        using var mixer = new ScoreLiveMixer("unused.rpf", piece, flatHeadroom: false, outputChannels: channels);
        Assert.Equal(channels, mixer.Channels);
        Assert.Equal(channels, mixer.FormatInfo?.ChannelCount);
        mixer.Change(0, ScoreSwitchTiming.Now);

        var buffer = new float[128 * channels];
        int got = mixer.ReadBytes(buffer);
        Assert.Equal(buffer.Length, got);
    }

    private static List<byte[]> EncodeSineOpusPackets(double freqHz, int frameCount20Ms, int channels = 2, float amplitude = 0.5f)
    {
        const int sampleRate = 48_000;
        const int frameSize = 960; // 20 ms at 48 kHz
        var encoder = OpusCodecFactory.CreateEncoder(sampleRate, channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = 96_000;

        var pcm = new float[frameSize * channels];
        var outBuf = new byte[1275];
        var packets = new List<byte[]>(frameCount20Ms);
        int sampleIndex = 0;

        for (int f = 0; f < frameCount20Ms; f++)
        {
            for (int i = 0; i < frameSize; i++)
            {
                float s = amplitude * MathF.Sin(2.0f * MathF.PI * (float)freqHz * sampleIndex / sampleRate);
                if (channels == 1)
                {
                    pcm[i] = s;
                }
                else
                {
                    pcm[i * 2] = s;
                    pcm[i * 2 + 1] = s;
                }
                sampleIndex++;
            }

            int encodedLen = encoder.Encode(pcm.AsSpan(), frameSize, outBuf.AsSpan(), outBuf.Length);
            packets.Add(outBuf[..encodedLen]);
        }

        return packets;
    }

    [Fact]
    public void OpusDataProvider_DecodesAndSeeksAccurately()
    {
        var packets = EncodeSineOpusPackets(440.0, frameCount20Ms: 50, channels: 2); // 1.0 s
        using var src = new InMemoryOpusPacketSource(packets, sourceChannels: 2, preSkipSamples: 0, outputGainQ78: 0);
        using var provider = new AwcOpusDataProvider(src, ownsSource: false);

        Assert.True(provider.CanSeek);
        Assert.Equal(48_000, provider.SampleRate);
        Assert.Equal(SampleFormat.F32, provider.SampleFormat);
        Assert.Equal(50 * 960 * 2, provider.Length);

        var buf = new float[4096];
        int got = provider.ReadBytes(buf);
        Assert.Equal(4096, got);
        Assert.Equal(4096, provider.Position);
        Assert.Contains(buf, v => MathF.Abs(v) > 0.05f);

        // Seek to 0.5 s (24,000 frames = 48,000 stereo samples)
        int halfOffset = 24_000 * 2;
        provider.Seek(halfOffset);
        Assert.Equal(halfOffset, provider.Position);

        Array.Clear(buf);
        int gotAfterSeek = provider.ReadBytes(buf);
        Assert.Equal(4096, gotAfterSeek);
        Assert.Equal(halfOffset + 4096, provider.Position);
        Assert.Contains(buf, v => MathF.Abs(v) > 0.05f);
    }

    [Fact]
    public void OpusDataProvider_AppliesOpusHeadLoudnessGain()
    {
        var packets = EncodeSineOpusPackets(440.0, frameCount20Ms: 20, channels: 1, amplitude: 0.4f);
        // -6 dB in Q7.8 = -6 * 256 = -1536
        using var srcUnity = new InMemoryOpusPacketSource(packets, sourceChannels: 1, outputGainQ78: 0);
        using var srcQuiet = new InMemoryOpusPacketSource(packets, sourceChannels: 1, outputGainQ78: -1536);
        using var pUnity = new AwcOpusDataProvider(srcUnity, ownsSource: false);
        using var pQuiet = new AwcOpusDataProvider(srcQuiet, ownsSource: false);

        var bUnity = new float[9600];
        var bQuiet = new float[9600];
        pUnity.ReadBytes(bUnity);
        pQuiet.ReadBytes(bQuiet);

        float peakUnity = bUnity.Max(MathF.Abs);
        float peakQuiet = bQuiet.Max(MathF.Abs);
        Assert.True(peakUnity > 0.1f);
        Assert.InRange(peakQuiet / peakUnity, 0.45f, 0.55f); // ~0.501 for -6 dB
    }

    [Fact]
    public void DuckingGainEnvelope_DucksMusicSmoothlyUnderSpeech()
    {
        var env = new DuckingGainEnvelope([new DuckWindow(5.0, 10.0)], duckGain: 0.25f, rampSeconds: 0.35);

        Assert.Equal(1.0f, env.EvaluateAt(1.0), precision: 3);
        Assert.Equal(0.25f, env.EvaluateAt(7.5), precision: 3);
        Assert.Equal(1.0f, env.EvaluateAt(12.0), precision: 3);

        // Mid-ramp down at 5.0 - 0.175 = 4.825 s -> halfway between 1.0 and 0.25 = 0.625
        Assert.InRange(env.EvaluateAt(4.825), 0.60f, 0.65f);
    }

    [Fact]
    public void RadioItemMixProvider_NeverFadesSpeechAndDucksMusicUnderVoiceOverlay()
    {
        using var music = new ConstantProvider(0.8f, frames: 48_000 * 4); // 4 s
        using var voice = new ConstantProvider(0.5f, frames: 48_000 * 1); // 1 s
        using var mix = new RadioItemMixProvider(
            music,
            isSpeech: false,
            voiceOverlays: [new VoiceOverlay(1.0, voice, ownsProvider: false)],
            ownsPrimary: false);

        // Sample at 0.2 s (before duck window 1.0 - 0.35 = 0.65 s): pure music = 0.8
        var buf = new float[100];
        mix.Seek((int)(0.2 * 48_000) * 2);
        mix.ReadBytes(buf);
        Assert.InRange(buf[0], 0.78f, 0.82f);

        // Sample at 1.5 s (inside voice overlay): ducked music (0.8 * 0.25 = 0.2) + unfaded voice (0.5) = 0.7
        mix.Seek((int)(1.5 * 48_000) * 2);
        mix.ReadBytes(buf);
        Assert.InRange(buf[0], 0.68f, 0.72f);

        // Speech protection: isSpeech=true ignores fadeOut
        using var speech = new ConstantProvider(0.6f, frames: 48_000 * 2);
        using var speechMix = new RadioItemMixProvider(
            speech,
            isSpeech: true,
            fadeOut: new FadeSpec(0.0, 2.0, 0),
            ownsPrimary: false);
        speechMix.Seek(48_000 * 2); // halfway through where fadeOut would have halved it
        speechMix.ReadBytes(buf);
        Assert.InRange(buf[0], 0.59f, 0.61f);
    }

    [Fact]
    public void MultiStemDataProvider_IsSampleLockedAcrossMutesAndSeeks()
    {
        using var stemA = new ConstantProvider(0.3f, frames: 48_000);
        using var stemB = new ConstantProvider(0.4f, frames: 48_000);
        var chA = new StemChannel("Drums", stemA, isEnabled: true, ownsProvider: false);
        var chB = new StemChannel("Bass", stemB, isEnabled: true, ownsProvider: false);

        using var mixer = new MultiStemDataProvider([chA, chB]);
        var buf = new float[200];

        // Both enabled -> 0.3 + 0.4 = 0.7
        mixer.ReadBytes(buf);
        Assert.InRange(buf[0], 0.69f, 0.71f);
        Assert.Equal(stemA.Position, stemB.Position);

        // Mute stemB -> 0.3, but both stems still advance identically!
        chB.IsEnabled = false;
        mixer.ReadBytes(buf);
        Assert.InRange(buf[0], 0.29f, 0.31f);
        Assert.Equal(stemA.Position, stemB.Position);

        // Seek -> both stems seek to exact same sample
        mixer.Seek(10_000);
        Assert.Equal(10_000, stemA.Position);
        Assert.Equal(10_000, stemB.Position);
    }

    [Fact]
    public void SequentialBranchDataProvider_ChainsPiecesAndSilenceWithSeek()
    {
        using var p1 = new ConstantProvider(0.25f, frames: 4_800); // 0.1 s
        using var p2 = new ConstantProvider(0.75f, frames: 4_800); // 0.1 s
        using var branch = new SequentialBranchDataProvider([
            new BranchSegment("Opening", p1, ownsProvider: false),
            new BranchSegment("_SILENCE_", TimeSpan.FromSeconds(0.1)),
            new BranchSegment("Ending", p2, ownsProvider: false),
        ]);

        Assert.Equal(4_800 * 2 * 3, branch.Length);
        var buf = new float[16];

        branch.Seek(100);
        branch.ReadBytes(buf);
        Assert.InRange(buf[0], 0.24f, 0.26f);

        branch.Seek(4_800 * 2 + 100); // inside silence
        branch.ReadBytes(buf);
        Assert.Equal(0.0f, buf[0]);

        branch.Seek(4_800 * 4 + 100); // inside Ending
        branch.ReadBytes(buf);
        Assert.InRange(buf[0], 0.74f, 0.76f);
    }

    [Fact]
    public void WavWriter_WritesValid48kStereoPcm16Header()
    {
        using var src = new ConstantProvider(0.5f, frames: 4_800);
        string tmp = Path.Combine(Path.GetTempPath(), $"awc_wav_test_{Guid.NewGuid():N}.wav");
        try
        {
            double sec = WavWriter.WritePcm16(src, tmp);
            Assert.InRange(sec, 0.099, 0.101);
            var bytes = File.ReadAllBytes(tmp);
            Assert.Equal("RIFF"u8.ToArray(), bytes[0..4]);
            Assert.Equal("WAVE"u8.ToArray(), bytes[8..12]);
            Assert.Equal(48_000, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24, 4)));
            Assert.Equal(44 + 4_800 * 4, bytes.Length);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    private sealed class ConstantProvider : ISoundDataProvider
    {
        private readonly float _value;
        private int _pos;

        public ConstantProvider(float value, int frames)
        {
            _value = value;
            Length = frames * 2;
        }

        public int Position => _pos;
        public int Length { get; }
        public bool CanSeek => true;
        public SampleFormat SampleFormat => SampleFormat.F32;
        public int SampleRate => 48_000;
        public bool IsDisposed { get; private set; }
        public SoundFormatInfo? FormatInfo => null;

        public event EventHandler<EventArgs>? EndOfStreamReached;
        public event EventHandler<PositionChangedEventArgs>? PositionChanged;

        public int ReadBytes(Span<float> buffer)
        {
            int take = Math.Min(buffer.Length, Length - _pos);
            if (take <= 0)
            {
                EndOfStreamReached?.Invoke(this, EventArgs.Empty);
                return 0;
            }
            buffer[..take].Fill(_value);
            _pos += take;
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_pos));
            return take;
        }

        public void Seek(int offset) => _pos = Math.Clamp(offset, 0, Length) & ~1;
        public void Dispose() => IsDisposed = true;
    }
}
