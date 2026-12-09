using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

/// <summary>
/// Represents one synchronized stem inside a <see cref="MultiStemDataProvider"/>.
/// </summary>
public sealed class StemChannel : IDisposable
{
    private int _enabled = 1;
    private float _gain = 1.0f;

    public string Name { get; }
    public ISoundDataProvider Provider { get; }
    public bool OwnsProvider { get; }

    public bool IsEnabled
    {
        get => Volatile.Read(ref _enabled) != 0;
        set => Volatile.Write(ref _enabled, value ? 1 : 0);
    }

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 0.0f, 4.0f));
    }

    public StemChannel(string name, ISoundDataProvider provider, bool isEnabled = true, float gain = 1.0f, bool ownsProvider = true)
    {
        Name = name;
        Provider = provider;
        OwnsProvider = ownsProvider;
        IsEnabled = isEnabled;
        Gain = gain;
    }

    public void Dispose()
    {
        if (OwnsProvider)
        {
            Provider.Dispose();
        }
    }
}

/// <summary>
/// Sample-locked multi-stem mixer for Interactive Score and Mission Mixes.
/// Pulls exact matching sample counts from all stems on a single audio thread so stems can never drift,
/// even during seeks or live stem enable/mute toggles.
/// </summary>
public sealed class MultiStemDataProvider : ISoundDataProvider
{
    private readonly List<StemChannel> _stems;
    private readonly Lock _sync = new();
    private float[] _scratch = new float[4096];
    private int _positionSamples;
    private bool _eofFired;

    public IReadOnlyList<StemChannel> Stems => _stems;
    public int Position => Volatile.Read(ref _positionSamples);
    public int Length { get; }
    public bool CanSeek => _stems.All(s => s.Provider.CanSeek);
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; }
    public bool ApplySoftLimiter { get; set; } = true;

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    public MultiStemDataProvider(IEnumerable<StemChannel> stems)
    {
        _stems = [.. stems];
        Length = _stems.Count == 0 ? 0 : _stems.Max(s => s.Provider.Length);
        FormatInfo = new SoundFormatInfo
        {
            FormatName = "Multi-Stem Mix",
            FormatIdentifier = "multistem",
            ChannelCount = 2,
            SampleRate = SampleRate,
            Duration = TimeSpan.FromSeconds(Length / (2.0 * SampleRate)),
        };
    }

    public int ReadBytes(Span<float> buffer)
    {
        if (IsDisposed || buffer.IsEmpty || _stems.Count == 0)
        {
            return 0;
        }

        int maxRead = 0;
        lock (_sync)
        {
            if (_scratch.Length < buffer.Length)
            {
                _scratch = new float[buffer.Length];
            }

            buffer.Clear();
            var scratchSpan = _scratch.AsSpan(0, buffer.Length);

            foreach (var stem in _stems)
            {
                // Always pull from every stem to keep sample positions 100% locked even when muted!
                int got = stem.Provider.ReadBytes(scratchSpan);
                if (got > maxRead)
                {
                    maxRead = got;
                }

                if (!stem.IsEnabled || got <= 0)
                {
                    continue;
                }

                float gain = stem.Gain;
                for (int i = 0; i < got; i++)
                {
                    buffer[i] += scratchSpan[i] * gain;
                }
            }

            if (ApplySoftLimiter && maxRead > 0)
            {
                for (int i = 0; i < maxRead; i++)
                {
                    float x = buffer[i];
                    if (x > 1.0f || x < -1.0f)
                    {
                        buffer[i] = MathF.Tanh(x);
                    }
                }
            }

            _positionSamples += maxRead;
        }

        if (maxRead > 0)
        {
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_positionSamples));
        }

        if (maxRead == 0 && !_eofFired)
        {
            _eofFired = true;
            EndOfStreamReached?.Invoke(this, EventArgs.Empty);
        }

        return maxRead;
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
            foreach (var stem in _stems)
            {
                int stemOffset = Math.Min(clamped, stem.Provider.Length) & ~1;
                stem.Provider.Seek(stemOffset);
            }

            _positionSamples = clamped;
            _eofFired = false;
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
        foreach (var stem in _stems)
        {
            stem.Dispose();
        }
    }
}
