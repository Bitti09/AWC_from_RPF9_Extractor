using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

/// <summary>
/// Metadata describing a scheduled fade on a radio item (from archive audio config or club/mix crossfade).
/// </summary>
public readonly record struct FadeSpec(double StartSeconds, double DurationSeconds, int CurveShape);

/// <summary>
/// A scheduled voice overlay (e.g. DJ intro/outro or advert/news lead-in) placed on a radio music track
/// according to its AWC <c>0xBD</c> <c>dj</c> marker windows.
/// </summary>
public sealed class VoiceOverlay : IDisposable
{
    public double StartSeconds { get; }
    public ISoundDataProvider Provider { get; }
    public bool OwnsProvider { get; }
    public double DurationSeconds => Provider.Length / (2.0 * Provider.SampleRate);

    public VoiceOverlay(double startSeconds, ISoundDataProvider provider, bool ownsProvider = true)
    {
        StartSeconds = Math.Max(0.0, startSeconds);
        Provider = provider;
        OwnsProvider = ownsProvider;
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
/// Metadata-driven radio playback deck supporting:
/// - Archive fade-in/fade-out curves (speech is never faded when <see cref="IsSpeech"/> is true)
/// - DJ talk ducking over music without attenuating the voice overlay
/// - Optional looping background music bed (<see cref="BedGain"/> = 0.25) under DJ talk
/// - Dual-deck crossfade / handover mixing between outgoing and incoming items
/// </summary>
public sealed class RadioItemMixProvider : ISoundDataProvider
{
    private readonly ISoundDataProvider _primary;
    private readonly bool _ownsPrimary;
    private readonly List<VoiceOverlay> _overlays;
    private readonly ISoundDataProvider? _musicBed;
    private readonly bool _ownsBed;
    private readonly DuckingGainEnvelope _duckEnvelope;
    private readonly FadeSpec? _fadeIn;
    private readonly FadeSpec? _fadeOut;
    private readonly Lock _sync = new();

    private float[] _voiceScratch = new float[4096];
    private float[] _bedScratch = new float[4096];
    private int _positionSamples;
    private bool _eofFired;

    public bool IsSpeech { get; }
    public float BedGain { get; }
    public int Position => Volatile.Read(ref _positionSamples);
    public int Length { get; }
    public bool CanSeek => _primary.CanSeek;
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => AudioPipelineConfig.DefaultSampleRate;
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; }

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    public RadioItemMixProvider(
        ISoundDataProvider primary,
        bool isSpeech = false,
        FadeSpec? fadeIn = null,
        FadeSpec? fadeOut = null,
        IEnumerable<VoiceOverlay>? voiceOverlays = null,
        ISoundDataProvider? musicBed = null,
        float bedGain = DuckingGainEnvelope.DefaultDuckGain,
        double? maxDurationSeconds = null,
        bool ownsPrimary = true,
        bool ownsBed = true,
        IEnumerable<DuckWindow>? extraDuckWindows = null)
    {
        _primary = primary;
        _ownsPrimary = ownsPrimary;
        IsSpeech = isSpeech;
        // Speech protection rule: speech is never faded.
        _fadeIn = isSpeech ? null : fadeIn;
        _fadeOut = isSpeech ? null : fadeOut;
        _overlays = voiceOverlays is null ? [] : [.. voiceOverlays];
        _musicBed = musicBed;
        _ownsBed = ownsBed;
        BedGain = Math.Clamp(bedGain, 0.0f, 1.0f);

        var duckWindows = _overlays.Select(o => new DuckWindow(o.StartSeconds, o.StartSeconds + o.DurationSeconds));
        if (extraDuckWindows is not null)
        {
            duckWindows = duckWindows.Concat(extraDuckWindows);
        }
        _duckEnvelope = new DuckingGainEnvelope(duckWindows);

        int rawLen = primary.Length & ~1;
        if (maxDurationSeconds.HasValue)
        {
            int cap = ((int)Math.Round(maxDurationSeconds.Value * SampleRate) * 2) & ~1;
            rawLen = Math.Min(rawLen, cap);
        }

        Length = rawLen;
        FormatInfo = new SoundFormatInfo
        {
            FormatName = "Radio Mix",
            FormatIdentifier = "radiomix",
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

        int written;
        lock (_sync)
        {
            int remaining = Length - _positionSamples;
            if (remaining <= 0)
            {
                written = 0;
            }
            else
            {
                int toRead = Math.Min(buffer.Length, remaining) & ~1;
                var target = buffer[..toRead];
                written = _primary.ReadBytes(target);

                if (written > 0)
                {
                    int startFrame = _positionSamples / 2;
                    int frames = written / 2;

                    // 1. Apply archive fade-in/fade-out and DJ talk ducking to primary music
                    for (int f = 0; f < frames; f++)
                    {
                        double sec = (startFrame + f) / (double)SampleRate;
                        float gain = _duckEnvelope.EvaluateAt(sec);

                        if (_fadeIn is { DurationSeconds: > 0 } fi && sec < fi.StartSeconds + fi.DurationSeconds)
                        {
                            double x = (sec - fi.StartSeconds) / fi.DurationSeconds;
                            gain *= CrossfadeCurves.Evaluate(fi.CurveShape, x);
                        }

                        if (_fadeOut is { DurationSeconds: > 0 } fo && sec >= fo.StartSeconds)
                        {
                            double x = (sec - fo.StartSeconds) / fo.DurationSeconds;
                            gain *= CrossfadeCurves.EvaluateFadeOut(fo.CurveShape, x);
                        }

                        target[f * 2] *= gain;
                        target[f * 2 + 1] *= gain;
                    }

                    // 2. Mix optional looping music bed under DJ talk
                    if (_musicBed is not null)
                    {
                        EnsureScratch(ref _bedScratch, written);
                        int bedPos = 0;
                        while (bedPos < written)
                        {
                            int gotBed = _musicBed.ReadBytes(_bedScratch.AsSpan(bedPos, written - bedPos));
                            if (gotBed <= 0)
                            {
                                if (_musicBed.CanSeek && _musicBed.Length > 0)
                                {
                                    _musicBed.Seek(0);
                                    continue;
                                }
                                break;
                            }
                            bedPos += gotBed;
                        }

                        // Apply 0.35s fade-in at start and 0.35s fade-out at end of music bed (matching radio/awc_dj.py)
                        double bedRampSec = 0.35;
                        double totalDurSec = Length / (2.0 * SampleRate);
                        for (int i = 0; i < bedPos; i += 2)
                        {
                            double t = (_positionSamples + i) / (2.0 * SampleRate);
                            float ramp = 1.0f;
                            if (t < bedRampSec) ramp = (float)Math.Clamp(t / bedRampSec, 0.0, 1.0);
                            else if (totalDurSec - t < bedRampSec) ramp = (float)Math.Clamp((totalDurSec - t) / bedRampSec, 0.0, 1.0);
                            float g = BedGain * ramp;
                            target[i] += _bedScratch[i] * g;
                            if (i + 1 < bedPos) target[i + 1] += _bedScratch[i + 1] * g;
                        }
                    }

                    // 3. Mix unfaded DJ voice overlays at their exact 0xBD window offsets
                    foreach (var overlay in _overlays)
                    {
                        int ovStartSample = ((int)Math.Round(overlay.StartSeconds * SampleRate) * 2) & ~1;
                        int ovEndSample = ovStartSample + (overlay.Provider.Length & ~1);
                        int chunkStart = _positionSamples;
                        int chunkEnd = _positionSamples + written;

                        int overlapStart = Math.Max(chunkStart, ovStartSample);
                        int overlapEnd = Math.Min(chunkEnd, ovEndSample);
                        if (overlapEnd <= overlapStart)
                        {
                            continue;
                        }

                        int count = overlapEnd - overlapStart;
                        EnsureScratch(ref _voiceScratch, count);
                        int ovSeek = overlapStart - ovStartSample;
                        if (overlay.Provider.CanSeek && overlay.Provider.Position != ovSeek)
                        {
                            overlay.Provider.Seek(ovSeek);
                        }

                        int gotVoice = overlay.Provider.ReadBytes(_voiceScratch.AsSpan(0, count));
                        int destOff = overlapStart - chunkStart;
                        for (int i = 0; i < gotVoice; i++)
                        {
                            target[destOff + i] += _voiceScratch[i];
                        }
                    }

                    // 4. Safety ceiling limiter at 0.89 (-1.0 dBFS, matching radio/awc_dj.py alimiter=limit=0.89)
                    const float limit = 0.89f;
                    for (int i = 0; i < written; i++)
                    {
                        float x = target[i];
                        if (x > limit)
                        {
                            target[i] = limit + (1.0f - limit) * MathF.Tanh((x - limit) / (1.0f - limit));
                        }
                        else if (x < -limit)
                        {
                            target[i] = -limit - (1.0f - limit) * MathF.Tanh((-x - limit) / (1.0f - limit));
                        }
                    }

                    _positionSamples += written;
                }
            }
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
            _primary.Seek(clamped);
            if (_musicBed is not null && _musicBed.CanSeek && _musicBed.Length > 0)
            {
                int bedOffset = (clamped % _musicBed.Length) & ~1;
                _musicBed.Seek(bedOffset);
            }
            _positionSamples = clamped;
            _eofFired = false;
        }

        PositionChanged?.Invoke(this, new PositionChangedEventArgs(clamped));
    }

    private static void EnsureScratch(ref float[] scratch, int needed)
    {
        if (scratch.Length < needed)
        {
            scratch = new float[needed];
        }
    }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        if (_ownsPrimary)
        {
            _primary.Dispose();
        }

        foreach (var ov in _overlays)
        {
            ov.Dispose();
        }

        if (_ownsBed)
        {
            _musicBed?.Dispose();
        }
    }
}
