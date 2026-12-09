using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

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

    public BranchSegment(string label, ISoundDataProvider provider, bool ownsProvider = true)
    {
        Label = label;
        Provider = provider;
        LengthSamples = provider.Length & ~1;
        OwnsProvider = ownsProvider;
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
    private readonly Lock _sync = new();

    private int _currentSegmentIndex;
    private int _currentSegmentOffset;
    private int _positionSamples;
    private bool _eofFired;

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

    public SequentialBranchDataProvider(IEnumerable<BranchSegment> segments)
    {
        _segments = [.. segments];
        _segmentStarts = new int[_segments.Count];
        int cursor = 0;
        for (int i = 0; i < _segments.Count; i++)
        {
            _segmentStarts[i] = cursor;
            cursor += _segments[i].LengthSamples;
        }

        Length = cursor;
        FormatInfo = new SoundFormatInfo
        {
            FormatName = "Branch Mix",
            FormatIdentifier = "branchmix",
            ChannelCount = 2,
            SampleRate = SampleRate,
            Duration = TimeSpan.FromSeconds(Length / (2.0 * SampleRate)),
        };
    }

    public int ReadBytes(Span<float> buffer)
    {
        if (IsDisposed || buffer.IsEmpty)
        {
            return 0;
        }

        int written = 0;
        lock (_sync)
        {
            while (written < buffer.Length && _currentSegmentIndex < _segments.Count)
            {
                var seg = _segments[_currentSegmentIndex];
                int remainingInSeg = seg.LengthSamples - _currentSegmentOffset;
                if (remainingInSeg <= 0)
                {
                    AdvanceSegmentLocked();
                    continue;
                }

                int take = Math.Min(remainingInSeg, buffer.Length - written);
                var slice = buffer.Slice(written, take);
                if (seg.IsSilence)
                {
                    slice.Clear();
                    written += take;
                    _currentSegmentOffset += take;
                }
                else
                {
                    int got = seg.Provider!.ReadBytes(slice);
                    if (got <= 0)
                    {
                        AdvanceSegmentLocked();
                        continue;
                    }

                    written += got;
                    _currentSegmentOffset += got;
                }
            }

            _positionSamples += written;
        }

        if (written > 0)
        {
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_positionSamples));
        }

        if (written == 0 && !_eofFired)
        {
            _eofFired = true;
            EndOfStreamReached?.Invoke(this, EventArgs.Empty);
        }

        return written;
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
            _currentSegmentIndex = _segments.Count;
            _currentSegmentOffset = 0;

            for (int i = 0; i < _segments.Count; i++)
            {
                int segStart = _segmentStarts[i];
                int segEnd = segStart + _segments[i].LengthSamples;
                if (clamped < segEnd || (i == _segments.Count - 1 && clamped == segEnd))
                {
                    _currentSegmentIndex = i;
                    _currentSegmentOffset = clamped - segStart;
                    if (!_segments[i].IsSilence)
                    {
                        _segments[i].Provider!.Seek(_currentSegmentOffset);
                    }
                    break;
                }
            }

            _positionSamples = clamped;
        }

        PositionChanged?.Invoke(this, new PositionChangedEventArgs(clamped));
    }

    private void AdvanceSegmentLocked()
    {
        _currentSegmentIndex++;
        _currentSegmentOffset = 0;
        if (_currentSegmentIndex < _segments.Count && !_segments[_currentSegmentIndex].IsSilence)
        {
            _segments[_currentSegmentIndex].Provider!.Seek(0);
        }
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
