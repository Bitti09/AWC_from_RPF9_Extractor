using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

/// <summary>
/// True gapless, overlapping dual-deck SoundFlow <see cref="ISoundDataProvider"/> for live radio.
/// Allows an outgoing radio item (fading out) and an incoming radio item (cued in &amp; fading in,
/// or an overlapping jingle/DJ/advert) to sum sample-accurately in the same 48 kHz stereo float32 stream.
/// </summary>
public sealed class DualDeckRadioProvider : ISoundDataProvider
{
    private sealed class ActiveDeck(ISoundDataProvider provider, bool ownsProvider) : IDisposable
    {
        public ISoundDataProvider Provider { get; } = provider;
        public bool OwnsProvider { get; } = ownsProvider;
        public bool Finished { get; set; }

        public void Dispose()
        {
            if (OwnsProvider)
            {
                Provider.Dispose();
            }
        }
    }

    private readonly List<ActiveDeck> _decks = [];
    private readonly Lock _sync = new();
    private float[] _scratch = new float[4096];
    private int _positionSamples;

    public int ActiveDeckCount
    {
        get { lock (_sync) return _decks.Count; }
    }

    public int Position => Volatile.Read(ref _positionSamples);
    public int Length => int.MaxValue; // Continuous live broadcast stream
    public bool CanSeek => false;
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; } = new()
    {
        FormatName = "Live Dual-Deck Radio",
        FormatIdentifier = "radiodualdeck",
        ChannelCount = 2,
        SampleRate = AudioPipelineConfig.DefaultSampleRate,
    };

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    /// <summary>
    /// Adds a new deck to the live mix immediately (existing decks keep playing out their fade-outs).
    /// </summary>
    public void QueueDeck(ISoundDataProvider provider, double startOffsetSeconds = 0.0, bool ownsProvider = true)
    {
        if (IsDisposed) return;
        if (startOffsetSeconds > 0.0 && provider.CanSeek)
        {
            int sampleOffset = ((int)Math.Round(startOffsetSeconds * provider.SampleRate) * 2) & ~1;
            provider.Seek(sampleOffset);
        }

        lock (_sync)
        {
            _decks.Add(new ActiveDeck(provider, ownsProvider));
        }
    }

    /// <summary>
    /// Replaces all active decks immediately (used when tuning to a different radio station).
    /// </summary>
    public void ReplaceAll(ISoundDataProvider provider, double startOffsetSeconds = 0.0, bool ownsProvider = true)
    {
        if (IsDisposed) return;
        if (startOffsetSeconds > 0.0 && provider.CanSeek)
        {
            int sampleOffset = ((int)Math.Round(startOffsetSeconds * provider.SampleRate) * 2) & ~1;
            provider.Seek(sampleOffset);
        }

        lock (_sync)
        {
            foreach (var d in _decks) d.Dispose();
            _decks.Clear();
            _decks.Add(new ActiveDeck(provider, ownsProvider));
        }
    }

    public int ReadBytes(Span<float> buffer)
    {
        if (IsDisposed || buffer.IsEmpty)
        {
            return 0;
        }

        buffer.Clear();
        lock (_sync)
        {
            if (_decks.Count == 0)
            {
                return buffer.Length; // Continuous silence until next item cues in
            }

            if (_scratch.Length < buffer.Length)
            {
                _scratch = new float[buffer.Length];
            }

            var scratchSpan = _scratch.AsSpan(0, buffer.Length);
            for (int d = _decks.Count - 1; d >= 0; d--)
            {
                var deck = _decks[d];
                int got = deck.Provider.ReadBytes(scratchSpan);
                if (got <= 0)
                {
                    deck.Finished = true;
                    deck.Dispose();
                    _decks.RemoveAt(d);
                    continue;
                }

                for (int i = 0; i < got; i++)
                {
                    buffer[i] += scratchSpan[i];
                }
            }

            for (int i = 0; i < buffer.Length; i++)
            {
                float x = buffer[i];
                if (x > 1.0f || x < -1.0f)
                {
                    buffer[i] = MathF.Tanh(x);
                }
            }

            _positionSamples += buffer.Length;
        }

        PositionChanged?.Invoke(this, new PositionChangedEventArgs(_positionSamples));
        return buffer.Length;
    }

    public void Seek(int offset)
    {
        // Live radio stream is driven by the UTC programme clock.
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        lock (_sync)
        {
            foreach (var d in _decks) d.Dispose();
            _decks.Clear();
        }
        EndOfStreamReached?.Invoke(this, EventArgs.Empty);
    }
}
