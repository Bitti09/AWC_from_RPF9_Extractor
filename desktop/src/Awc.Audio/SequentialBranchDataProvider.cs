using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

/// <summary>
/// Transition strategy applied between consecutive non-silence segments in <see cref="SequentialBranchDataProvider"/>.
/// </summary>
public enum BranchTransitionMode
{
    /// <summary>1-bar beat-synced equal-power crossfade when BPMs match (±2 BPM), otherwise 1.5 s crossfade.</summary>
    Auto,
    /// <summary>Fixed 1.5 s equal-power crossfade between parts.</summary>
    Crossfade1500ms,
    /// <summary>2.0 s silence pause between parts.</summary>
    Pause2s,
    /// <summary>Direct cut (no overlap, no added silence).</summary>
    HardCut,
}

/// <summary>
/// One segment inside a <see cref="SequentialBranchDataProvider"/> (either a piece provider or a silence pause).
/// </summary>
public sealed class BranchSegment : IDisposable
{
    public string Label { get; }
    public ISoundDataProvider? Provider { get; }
    public int LengthSamples { get; }
    public bool IsSilence => Provider is null;
    public bool OwnsProvider { get; }
    public double Bpm { get; }
    public int BeatsPerBar { get; }

    public BranchSegment(
        string label,
        ISoundDataProvider provider,
        bool ownsProvider = true,
        double bpm = 0.0,
        int beatsPerBar = 4)
    {
        Label = label;
        Provider = provider;
        LengthSamples = provider.Length & ~1;
        OwnsProvider = ownsProvider;
        Bpm = bpm;
        BeatsPerBar = beatsPerBar is >= 1 and <= 16 ? beatsPerBar : 4;
    }

    public BranchSegment(string label, TimeSpan silenceDuration)
    {
        Label = label;
        Provider = null;
        LengthSamples = ((int)Math.Round(silenceDuration.TotalSeconds * AudioPipelineConfig.DefaultSampleRate) * 2) & ~1;
    }

    public void Dispose()
    {
        if (OwnsProvider)
        {
            Provider?.Dispose();
        }
    }
}

/// <summary>
/// Chains ordered score/mission pieces (including <see cref="MultiStemDataProvider"/> instances) and
/// <c>_SILENCE_</c> pauses into a single gapless, seekable in-process <see cref="ISoundDataProvider"/>
/// for "Play branch mix" with zero temporary files.
/// </summary>
public sealed class SequentialBranchDataProvider : ISoundDataProvider
{
    private readonly List<BranchSegment> _segments;
    private readonly int[] _segmentStarts;
    private readonly int[] _overlapAfter;
    private readonly int[] _pauseAfter;
    private readonly Lock _sync = new();

    private int _currentSegmentIndex;
    private int _positionSamples;
    private bool _eofFired;

    public BranchTransitionMode TransitionMode { get; }
    public IReadOnlyList<BranchSegment> Segments => _segments;
    public int CurrentSegmentIndex => Volatile.Read(ref _currentSegmentIndex);
    public double GetSegmentStartSeconds(int index) =>
        index >= 0 && index < _segmentStarts.Length ? _segmentStarts[index] / (2.0 * SampleRate) : 0.0;
    public int Position => Volatile.Read(ref _positionSamples);
    public int Length { get; }
    public bool CanSeek => _segments.All(s => s.IsSilence || s.Provider!.CanSeek);
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; }

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    public SequentialBranchDataProvider(
        IEnumerable<BranchSegment> segments,
        BranchTransitionMode transitionMode = BranchTransitionMode.HardCut)
    {
        TransitionMode = transitionMode;
        _segments = [.. segments];
        _segmentStarts = new int[_segments.Count];
        _overlapAfter = new int[_segments.Count];
        _pauseAfter = new int[_segments.Count];

        int cursor = 0;
        for (int i = 0; i < _segments.Count; i++)
        {
            _segmentStarts[i] = cursor;
            cursor += _segments[i].LengthSamples;
            if (i + 1 < _segments.Count)
            {
                var (overlap, pause) = ComputeTransition(_segments[i], _segments[i + 1], transitionMode, SampleRate);
                _overlapAfter[i] = overlap;
                _pauseAfter[i] = pause;
                cursor = cursor - overlap + pause;
            }
        }

        Length = Math.Max(0, cursor);
        FormatInfo = new SoundFormatInfo
        {
            FormatName = "Branch Mix",
            FormatIdentifier = "branchmix",
            ChannelCount = 2,
            SampleRate = SampleRate,
            Duration = TimeSpan.FromSeconds(Length / (2.0 * SampleRate)),
        };
    }

    public static (int OverlapSamples, int PauseSamples) ComputeTransition(
        BranchSegment prev,
        BranchSegment next,
        BranchTransitionMode mode,
        int sampleRate)
    {
        if (prev.IsSilence || next.IsSilence || mode == BranchTransitionMode.HardCut)
            return (0, 0);

        if (mode == BranchTransitionMode.Pause2s)
            return (0, (sampleRate * 2 * 2) & ~1);

        double seconds = 1.5;
        if (mode == BranchTransitionMode.Auto
            && prev.Bpm >= 20.0 && next.Bpm >= 20.0
            && Math.Abs(prev.Bpm - next.Bpm) <= 2.0)
        {
            double avgBpm = 0.5 * (prev.Bpm + next.Bpm);
            seconds = Math.Clamp(prev.BeatsPerBar * (60.0 / avgBpm), 0.5, 4.0);
        }

        int desiredSamples = ((int)Math.Round(seconds * sampleRate) * 2) & ~1;
        int maxAllowed = (int)(Math.Min(prev.LengthSamples, next.LengthSamples) * 0.45) & ~1;
        return (Math.Max(0, Math.Min(desiredSamples, maxAllowed)), 0);
    }

    public int ReadBytes(Span<float> buffer)
    {
        if (IsDisposed || buffer.IsEmpty)
        {
            return 0;
        }

        int avail = Math.Min(buffer.Length & ~1, Length - _positionSamples);
        if (avail <= 0)
        {
            if (!_eofFired)
            {
                _eofFired = true;
                EndOfStreamReached?.Invoke(this, EventArgs.Empty);
            }
            return 0;
        }

        lock (_sync)
        {
            int pos = _positionSamples;
            avail = Math.Min(buffer.Length & ~1, Length - pos);
            if (avail <= 0)
            {
                if (!_eofFired)
                {
                    _eofFired = true;
                    EndOfStreamReached?.Invoke(this, EventArgs.Empty);
                }
                return 0;
            }

            var outSlice = buffer[..avail];
            outSlice.Clear();

            int activeIdx = 0;
            Span<float> scratch = avail <= 8192 ? stackalloc float[avail] : new float[avail];

            for (int i = 0; i < _segments.Count; i++)
            {
                var seg = _segments[i];
                if (seg.IsSilence || seg.LengthSamples <= 0) continue;

                int segStart = _segmentStarts[i];
                int segEnd = segStart + seg.LengthSamples;
                int interStart = Math.Max(pos, segStart);
                int interEnd = Math.Min(pos + avail, segEnd);
                if (interStart >= interEnd) continue;

                activeIdx = i;
                int segOff = interStart - segStart;
                int outOff = interStart - pos;
                int len = interEnd - interStart;

                var dst = scratch.Slice(outOff, len);
                dst.Clear();
                seg.Provider!.Seek(segOff);
                int got = 0;
                while (got < len)
                {
                    int n = seg.Provider.ReadBytes(dst.Slice(got, len - got));
                    if (n <= 0) break;
                    got += n;
                }

                int fadeInLen = i > 0 ? _overlapAfter[i - 1] : 0;
                int fadeOutLen = _overlapAfter[i];
                int fadeOutStart = seg.LengthSamples - fadeOutLen;

                for (int k = 0; k < got; k += 2)
                {
                    int sOff = segOff + k;
                    float gain = 1.0f;
                    if (fadeInLen > 0 && sOff < fadeInLen)
                    {
                        float a = (sOff / 2 + 0.5f) / (fadeInLen / 2);
                        gain *= MathF.Sin(a * MathF.PI * 0.5f);
                    }
                    if (fadeOutLen > 0 && sOff >= fadeOutStart)
                    {
                        float a = ((sOff - fadeOutStart) / 2 + 0.5f) / (fadeOutLen / 2);
                        gain *= MathF.Cos(a * MathF.PI * 0.5f);
                    }

                    outSlice[outOff + k] += dst[k] * gain;
                    if (outOff + k + 1 < avail && k + 1 < got)
                        outSlice[outOff + k + 1] += dst[k + 1] * gain;
                }
            }

            AudioLimiter.ApplyStereoLinkedCeiling(outSlice);

            // Track currently playing segment index for UI highlight.
            for (int i = 0; i < _segments.Count; i++)
            {
                int start = _segmentStarts[i];
                int end = start + _segments[i].LengthSamples;
                if (pos >= start && pos < end)
                {
                    activeIdx = i;
                    break;
                }
            }
            _currentSegmentIndex = activeIdx;
            _positionSamples = pos + avail;
        }

        if (avail > 0)
        {
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_positionSamples));
        }

        return avail;
    }

    public void Seek(int offset)
    {
        if (IsDisposed || !CanSeek)
        {
            return;
        }

        int clamped = Math.Clamp(offset, 0, Length) & ~1;
        lock (_sync)
        {
            _eofFired = false;
            _positionSamples = clamped;
            for (int i = 0; i < _segments.Count; i++)
            {
                int segStart = _segmentStarts[i];
                int segEnd = segStart + _segments[i].LengthSamples;
                if (clamped >= segStart && (clamped < segEnd || i == _segments.Count - 1))
                {
                    _currentSegmentIndex = i;
                    break;
                }
            }
        }

        PositionChanged?.Invoke(this, new PositionChangedEventArgs(clamped));
    }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        foreach (var seg in _segments)
        {
            seg.Dispose();
        }
    }
}
