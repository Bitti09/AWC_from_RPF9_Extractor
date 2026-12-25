using Awc.Audio;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using Xunit;

namespace Awc.Tests;

public sealed class BranchTransitionTests
{
    private sealed class ConstProvider : ISoundDataProvider
    {
        private readonly float _value;
        private int _pos;

        public ConstProvider(int frames, float value)
        {
            Length = frames * 2;
            _value = value;
        }

        public int Position => _pos;
        public int Length { get; }
        public bool CanSeek => true;
        public SampleFormat SampleFormat => SampleFormat.F32;
        public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
        public bool IsDisposed { get; private set; }
        public SoundFormatInfo? FormatInfo => null;

#pragma warning disable CS0067
        public event EventHandler<EventArgs>? EndOfStreamReached;
        public event EventHandler<PositionChangedEventArgs>? PositionChanged;
#pragma warning restore CS0067

        public int ReadBytes(Span<float> buffer)
        {
            int take = Math.Min(buffer.Length & ~1, Length - _pos);
            for (int i = 0; i < take; i++) buffer[i] = _value;
            _pos += take;
            return take;
        }

        public void Seek(int offset) => _pos = Math.Clamp(offset & ~1, 0, Length);
        public void Dispose() => IsDisposed = true;
    }

    [Fact]
    public void AutoMode_UsesOneBarBeatSyncedCrossfade_WhenBpmMatches()
    {
        const int rate = AudioPipelineConfig.DefaultSampleRate;
        var a = new BranchSegment("A", new ConstProvider(rate * 10, 1f), bpm: 120, beatsPerBar: 4);
        var b = new BranchSegment("B", new ConstProvider(rate * 10, 1f), bpm: 121, beatsPerBar: 4);

        var (overlap, pause) = SequentialBranchDataProvider.ComputeTransition(a, b, BranchTransitionMode.Auto, rate);
        // 4 beats at 120.5 BPM ≈ 1.9917s
        Assert.Equal(0, pause);
        Assert.InRange(overlap / (2.0 * rate), 1.95, 2.05);
    }

    [Fact]
    public void AutoMode_UsesFixed1500msCrossfade_WhenBpmDiffers()
    {
        const int rate = AudioPipelineConfig.DefaultSampleRate;
        var a = new BranchSegment("A", new ConstProvider(rate * 10, 1f), bpm: 96, beatsPerBar: 4);
        var b = new BranchSegment("B", new ConstProvider(rate * 10, 1f), bpm: 135, beatsPerBar: 4);

        var (overlap, pause) = SequentialBranchDataProvider.ComputeTransition(a, b, BranchTransitionMode.Auto, rate);
        Assert.Equal(0, pause);
        Assert.Equal(1.5, overlap / (2.0 * rate), 3);
    }

    [Fact]
    public void Pause2sMode_AddsTwoSecondsSilence()
    {
        const int rate = AudioPipelineConfig.DefaultSampleRate;
        var a = new BranchSegment("A", new ConstProvider(rate * 5, 1f), bpm: 120);
        var b = new BranchSegment("B", new ConstProvider(rate * 5, 1f), bpm: 120);

        using var seq = new SequentialBranchDataProvider([a, b], BranchTransitionMode.Pause2s);
        Assert.Equal(12.0, seq.Length / (2.0 * rate), 3);
    }

    [Fact]
    public void Crossfade_MixesTailAndHeadWithEqualPower()
    {
        const int rate = AudioPipelineConfig.DefaultSampleRate;
        var a = new BranchSegment("A", new ConstProvider(rate * 4, 1.0f), bpm: 120);
        var b = new BranchSegment("B", new ConstProvider(rate * 4, 1.0f), bpm: 120);

        using var seq = new SequentialBranchDataProvider([a, b], BranchTransitionMode.Crossfade1500ms);
        Assert.Equal(6.5, seq.Length / (2.0 * rate), 3);

        // Midpoint of the 1.5s overlap (at 3.25s): raw sum is sqrt(2) ≈ 1.4142, cleanly limited into (0.95, 1.0].
        seq.Seek((int)(3.25 * rate) * 2);
        var buf = new float[2];
        int got = seq.ReadBytes(buf);
        Assert.Equal(2, got);
        Assert.InRange(buf[0], 0.95f, 1.0f);
        Assert.Equal(buf[0], buf[1], 5);
    }

    [Fact]
    public void AudioLimiter_IsBitExactBelowCeilingAndStereoLinkedAbove()
    {
        float[] below = [0.25f, -0.75f, 0.95f, -0.95f];
        AudioLimiter.ApplyStereoLinkedCeiling(below);
        Assert.Equal([0.25f, -0.75f, 0.95f, -0.95f], below);

        float[] above = [1.4f, 0.7f]; // exact 2:1 L/R ratio
        AudioLimiter.ApplyStereoLinkedCeiling(above);
        Assert.InRange(above[0], 0.95f, 1.0f);
        Assert.Equal(2.0f, above[0] / above[1], 4); // stereo ratio preserved exactly
    }
}
