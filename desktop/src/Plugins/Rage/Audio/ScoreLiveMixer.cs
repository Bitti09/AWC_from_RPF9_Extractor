using Awc.Plugin.Rage.Score;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;
using Awc.Core.Games;
using Awc.Audio;

namespace Awc.Plugin.Rage.Audio;

/// <summary>How a section change asked for by hand is timed (SparkIV: MusicSwitchTiming).</summary>
public enum ScoreSwitchTiming
{
    NextBar,
    NextBeat,
    Now,
}

/// <summary>A stem's live controls in a <see cref="ScoreLiveMixer"/>.</summary>
public sealed class LiveStem
{
    private float _gain = 1.0f;
    private float _pan;
    private float _depth;
    private int _muted;
    private int _soloed;

    public string Name { get; }
    /// <summary>The instrument group (the stem's parent bus), for the mixer's strips.</summary>
    public string Group { get; set; } = string.Empty;
    public LiveStem(string name) => Name = name;

    /// <summary>The fader on top of the mix the catalog describes (linear, 1 = as mixed).</summary>
    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 0.0f, 4.0f));
    }

    /// <summary>-1 left .. 0 centre .. 1 right (a balance: a stereo stem keeps its width).</summary>
    public float Pan
    {
        get => Volatile.Read(ref _pan);
        set => Volatile.Write(ref _pan, Math.Clamp(value, -1.0f, 1.0f));
    }

    /// <summary>0 front .. 1 back (5.1 / 7.1 output only).</summary>
    public float Depth
    {
        get => Volatile.Read(ref _depth);
        set => Volatile.Write(ref _depth, Math.Clamp(value, 0.0f, 1.0f));
    }

    public bool Muted
    {
        get => Volatile.Read(ref _muted) != 0;
        set => Volatile.Write(ref _muted, value ? 1 : 0);
    }

    public bool Soloed
    {
        get => Volatile.Read(ref _soloed) != 0;
        set => Volatile.Write(ref _soloed, value ? 1 : 0);
    }

    public override string ToString() => Name;
}

/// <summary>One clip that is sounding at a moment, for the player's view.</summary>
public sealed record LiveVoice(string Stem, long PosFrames, long LengthFrames, bool Loops, bool Fading);

/// <summary>What plays at one moment (the section, its position, its voices and the stems' peak levels).</summary>
public sealed class LiveMoment
{
    public int PartIndex { get; init; } = -1;
    public double Seconds { get; init; }
    public double PartSeconds { get; init; }
    public IReadOnlyList<LiveVoice> Voices { get; init; } = [];
    /// <summary>Peak per stem name (linear 0..1 of full scale, after its gain).</summary>
    public IReadOnlyDictionary<string, float> Peaks { get; init; } = new Dictionary<string, float>();
    public float MasterPeak { get; init; }
    public float PeakLeft { get; init; }
    public float PeakRight { get; init; }
    /// <summary>Peak per output channel (after the master and the limit).</summary>
    public float[] ChannelPeaks { get; init; } = [];
}

/// <summary>
/// A live player for the sections of one score piece, following SparkIV's <c>MusicMixer</c>: a section starts its
/// layers together, a clip loops at its AWC loop point (or plays once), a hand-picked change waits for the next bar
/// or beat of the playing section, a section goes on by itself with the next part of the piece, and a clip that the
/// next section keeps (same stem and track) goes on instead of restarting. Output is stereo; each stem has a live
/// gain, mute and solo, and its peak is measured for the view.
/// </summary>
public sealed class ScoreLiveMixer : ISoundDataProvider
{
    public const int Rate = AudioPipelineConfig.DefaultSampleRate;
    private const int FadeFrames = 480;         // 10 ms de-click for Jump() and loop crossfades
    private const int SectionFadeFrames = 2400; // 50 ms smooth fade-out when a section change cuts a running stem

    private sealed class Voice
    {
        public ScoreClip Clip = null!;
        public ScoreClipAudio Audio = null!;
        public long Start;
        public long Pos;
        public long LoopStart;
        public float[]? FadeTarget;
        public bool LinearTarget;
        public bool Done;
        public long FadeLeft = -1;
        public long FadeOutTotal = FadeFrames;
        public bool IsHit;
        public long FadeIn;
        public long FadeInTotal = FadeFrames;
        public List<ScoreGainCurve>? Curves;
        public List<StereoBiquadFilter>? Filters;
        public StereoBiquadFilter? DynamicLpf;
        public StereoBiquadFilter? DynamicHpf;
        public long ElapsedFrames;
    }

    private readonly object _gate = new();
    private readonly string _archivePath;
    private readonly bool _flatHeadroom;
    private readonly IReadOnlyDictionary<uint, List<ScoreGainCurve>>? _clipCurves;
    private readonly IReadOnlyDictionary<uint, List<ScoreFilterMod>>? _clipFilters;
    private readonly List<ScorePart> _parts;
    private readonly List<Voice> _voices = [];
    private readonly List<(long Frame, int Part)> _partQueue = [];
    private readonly Dictionary<string, LiveStem> _stems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(LiveMoment Moment, long Frame)> _moments = new();
    private readonly HashSet<uint> _playedHandles = [];
    private readonly int _channels;
    private readonly float[] _channelPeaks = [];
    private readonly float[] _gl = [];
    private readonly float[] _gr = [];

    private long _now;
    private long _partStart;
    private int _partIndex = -1;
    private bool _followSections = true;
    private bool _loopPiece;
    private float _master = 1.0f;
    private float _masterPeak;
    private float _masterL;
    private float _masterR;

    public ScoreLiveMixer(
        string archivePath,
        ScorePiece piece,
        bool flatHeadroom = false,
        int outputChannels = 2,
        bool sequentialParts = false,
        IReadOnlyDictionary<uint, List<ScoreGainCurve>>? clipCurves = null,
        IReadOnlyDictionary<uint, List<ScoreFilterMod>>? clipFilters = null)
    {
        _archivePath = archivePath;
        _flatHeadroom = flatHeadroom;
        _clipCurves = clipCurves;
        _clipFilters = clipFilters;
        _channels = outputChannels is 6 or 8 ? outputChannels : 2;
        _channelPeaks = new float[_channels];
        _gl = new float[_channels];
        _gr = new float[_channels];
        FormatInfo = new SoundFormatInfo { SampleRate = Rate, ChannelCount = _channels };
        _parts = piece.Parts.ToList();
        foreach (var stem in piece.Parts.SelectMany(p => p.Clips).Select(c => c.StemName).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            _stems.TryAdd(stem, new LiveStem(stem));
        }

        // A piece's parts follow each other; a score's sections follow only the follow the data names.
        if (sequentialParts && _parts.Count > 0)
        {
            for (int i = 0; i + 1 < _parts.Count; i++) _parts[i].FollowIndex = i + 1;
        }

        if (_parts.Count > 0)
        {
            _partIndex = 0;
        }
    }

    public IReadOnlyList<ScorePart> Parts => _parts;
    public IReadOnlyDictionary<string, LiveStem> Stems => _stems;
    public int PartIndex { get { lock (_gate) return _partIndex; } }
    public bool FollowSections { get => _followSections; set => _followSections = value; }
    public bool LoopPiece { get => _loopPiece; set => _loopPiece = value; }

    /// <summary>The level of the whole mix (linear, 1 = 0 dB).</summary>
    public float Master { get => _master; set => _master = Math.Clamp(value, 0f, 4f); }

    public int Channels => _channels;
    /// <summary>The speakers of the channels (WAVE_FORMAT_EXTENSIBLE), 0 for stereo.</summary>
    public int ChannelMask => _channels == 6
        ? 0x3F   // L R C LFE Ls Rs
        : _channels == 8 ? 0x63F : 0; // L R C LFE Lb Rb Ls Rs
    public int Position => (int)Math.Min(int.MaxValue, _now * _channels);
    public int Length => int.MaxValue & ~1;
    public bool CanSeek => false;
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => Rate;
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; private set; }

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    /// <summary>Decodes what the section and its follow need, so starting it does not stall the device thread.</summary>
    public void Prepare(int partIndex, CancellationToken ct = default)
    {
        if (partIndex < 0 || partIndex >= _parts.Count)
        {
            return;
        }

        var clips = new List<ScoreClip>();
        for (int i = partIndex, n = 0; i >= 0 && i < _parts.Count && n < 8; i = NextPart(i), n++)
        {
            clips.AddRange(_parts[i].Clips);
            if (!_followSections || !HasNext(i))
            {
                break;
            }
        }

        ScoreClipAudioCache.Prefetch(_archivePath, clips, ct);
    }

    /// <summary>Starts <paramref name="partIndex"/> at the next bar or beat of the playing section (or at once).</summary>
    public void Change(int partIndex, ScoreSwitchTiming timing)
    {
        if (partIndex < 0 || partIndex >= _parts.Count)
        {
            return;
        }

        lock (_gate)
        {
            long at = _now;
            var current = CurrentPart();
            if (current is not null && timing != ScoreSwitchTiming.Now && _voices.Any(v => !v.Done))
            {
                double unit = timing == ScoreSwitchTiming.NextBeat ? SecondsPerBeat(current) : SecondsPerBar(current);
                long step = Math.Max(1, (long)Math.Round(unit * Rate));
                long since = _now - _partStart;
                at = _partStart + (since + step - 1) / step * step;
            }

            _partQueue.Clear();
            _partQueue.Add((at, partIndex));
        }
    }

    /// <summary>
    /// Starts a section on a sync grid of the playing one: at bar <paramref name="at"/> (1-based) of every
    /// <paramref name="cycle"/> bars counted from its start (a story action's type 124 grid). Now if nothing plays.
    /// </summary>
    public void ChangeOnGrid(int partIndex, int cycle, int at)
    {
        if (partIndex < 0 || partIndex >= _parts.Count)
        {
            return;
        }

        lock (_gate)
        {
            long when = _now;
            var current = CurrentPart();
            if (current is not null && cycle > 0 && _voices.Any(v => !v.Done))
            {
                long bar = Math.Max(1, (long)Math.Round(SecondsPerBar(current) * Rate));
                long since = Math.Max(0, _now - _partStart);
                long k = (since + bar - 1) / bar;
                int target = Math.Clamp(at, 1, cycle) - 1;
                while (k % cycle != target) k++;
                when = _partStart + k * bar;
            }

            _partQueue.Clear();
            _partQueue.Add((when, partIndex));
        }
    }

    /// <summary>Plays a clip once on top at the next beat (SparkIV's hit button).</summary>
    private void AttachAutomation(Voice v)
    {
        if (_clipCurves is not null && v.Clip.Handle != 0
            && _clipCurves.TryGetValue(v.Clip.Handle, out var rawCurves) && rawCurves.Count > 0)
        {
            v.Curves = rawCurves;
            for (int i = 0; i < rawCurves.Count; i++)
            {
                if (rawCurves[i].IsLpfCutoff && v.DynamicLpf is null)
                    v.DynamicLpf = new StereoBiquadFilter(0, Rate * 0.45f, 0.71f, Rate);
                if (rawCurves[i].IsHpfCutoff && v.DynamicHpf is null)
                    v.DynamicHpf = new StereoBiquadFilter(1, 20f, 0.71f, Rate);
            }
        }

        if (_clipFilters is not null && v.Clip.ClipHash != 0
            && _clipFilters.TryGetValue(v.Clip.ClipHash, out var rawFilters))
        {
            v.Filters = ScoreClipDsp.CreateFilters(rawFilters, Rate);
        }
    }

    public void Hit(ScoreClip clip)
    {
        var audio = ScoreClipAudioCache.Get(_archivePath, clip);
        if (audio is null)
        {
            return;
        }

        lock (_gate)
        {
            long at = _now;
            var current = CurrentPart();
            if (current is not null)
            {
                long step = Math.Max(1, (long)Math.Round(SecondsPerBeat(current) * Rate));
                at = _partStart + (_now - _partStart + step - 1) / step * step;
            }

            var hv = new Voice
            {
                Clip = clip, Audio = audio, Start = at, LoopStart = -1, IsHit = true,
            };
            AttachAutomation(hv);
            _voices.Add(hv);
        }
    }

    /// <summary>What is heard at <paramref name="audible"/> (a little behind what has been rendered).</summary>
    public LiveMoment Moment(long audible)
    {
        lock (_gate)
        {
            if (audible > _now || audible < 0) audible = _now;
            var part = CurrentPart();
            var voices = new List<LiveVoice>();
            foreach (var v in _voices)
            {
                if (v.Done || v.Start > audible) continue;
                long frames = v.Audio.Pcm.Length / 2;
                long pos = v.Pos - (_now - audible);
                if (pos < 0)
                {
                    long loop = frames - v.LoopStart;
                    if (v.LoopStart < 0 || loop <= 0) continue;
                    pos = v.LoopStart + ((pos - v.LoopStart) % loop + loop) % loop;
                }

                voices.Add(new LiveVoice(v.Clip.StemName, pos, frames, v.LoopStart >= 0, v.FadeLeft >= 0));
            }

            var peaks = _moments.Count > 0 ? _moments.Last().Moment.Peaks : new Dictionary<string, float>();
            return new LiveMoment
            {
                PartIndex = _partIndex,
                Seconds = part is null ? 0 : Math.Max(0, (audible - _partStart) / (double)Rate),
                PartSeconds = part?.DurationSeconds ?? 0,
                Voices = voices,
                Peaks = peaks,
                MasterPeak = peaks.Count == 0 ? 0 : peaks.Values.Max(),
                PeakLeft = _masterL,
                PeakRight = _masterR,
                ChannelPeaks = (float[])_channelPeaks.Clone(),
            };
        }
    }

    public int ReadBytes(Span<float> buffer)
    {
        lock (_gate)
        {
            if (IsDisposed || buffer.IsEmpty)
            {
                return 0;
            }

            int channels = _channels;
            int frames = buffer.Length / channels;
            buffer.Clear();
            if (frames <= 0)
            {
                return 0;
            }

            var peaks = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            int done = 0;
            while (done < frames)
            {
                RunEvents();
                long end = _now + (frames - done);
                long next = NextEventFrame();
                if (next > _now && next < end) end = next;
                int n = (int)(end - _now);
                if (n > 0)
                {
                    Render(buffer, done * channels, n, peaks);
                    done += n;
                    _now += n;
                }
                else if (next == long.MaxValue)
                {
                    // nothing scheduled and nothing playing: silence to the end of the block
                    _now += frames - done;
                    done = frames;
                }
            }

            // master + stereo-linked soft limit (for stereo output), with a peak per output channel
            float peak = 0;
            Array.Clear(_channelPeaks);
            int totalSamples = frames * channels;
            for (int i = 0; i < totalSamples; i++)
                buffer[i] *= _master;

            if (channels == 2)
            {
                AudioLimiter.ApplyStereoLinkedCeiling(buffer[..totalSamples]);
                for (int i = 0; i < totalSamples; i++)
                {
                    float a = MathF.Abs(buffer[i]);
                    if (a > peak) peak = a;
                    int c = i & 1;
                    if (a > _channelPeaks[c]) _channelPeaks[c] = a;
                }
            }
            else
            {
                for (int i = 0; i < totalSamples; i++)
                {
                    float v = buffer[i];
                    if (v > 0.95f) v = 0.95f + 0.05f * MathF.Tanh((v - 0.95f) / 0.05f);
                    else if (v < -0.95f) v = -0.95f - 0.05f * MathF.Tanh((-v - 0.95f) / 0.05f);
                    buffer[i] = v;
                    float a = MathF.Abs(v);
                    if (a > peak) peak = a;
                    int c = i % channels;
                    if (a > _channelPeaks[c]) _channelPeaks[c] = a;
                }
            }

            _masterL = _channelPeaks[0];
            _masterR = channels > 1 ? _channelPeaks[1] : _channelPeaks[0];

            _voices.RemoveAll(v => v.Done);
            _masterPeak = peak > _masterPeak ? peak : Math.Max(0, _masterPeak - 0.01f);
            _moments.Enqueue((new LiveMoment
            {
                PartIndex = _partIndex, Seconds = (double)(_now - _partStart) / Rate,
                PartSeconds = CurrentPart()?.DurationSeconds ?? 0, Peaks = peaks, MasterPeak = peak,
            }, _now));
            while (_moments.Count > 2) _moments.Dequeue();

            PositionChanged?.Invoke(this, new PositionChangedEventArgs((int)Math.Min(int.MaxValue, _now * channels)));
            return frames * channels;
        }
    }

    public void Seek(int offset) { /* a live player only moves by changing sections or Jump(seconds) */ }

    /// <summary>
    /// Jumps to <paramref name="seconds"/> inside the currently playing section: every stem plays from
    /// where it would be at that time (counting <c>FromSeconds</c>, loops, and one-shot endings), and
    /// the follow section is rescheduled for the remaining duration.
    /// </summary>
    public void Jump(double seconds)
    {
        lock (_gate)
        {
            if (_partIndex < 0 || _partIndex >= _parts.Count) return;
            var part = _parts[_partIndex];
            double maxSec = part.DurationSeconds > 0.1 ? part.DurationSeconds - 0.05 : 0.0;
            long t = (long)Math.Round(Math.Clamp(seconds, 0.0, Math.Max(0.0, maxSec)) * Rate);

            foreach (var v in _voices)
            {
                if (!v.Done && !v.IsHit && v.FadeLeft < 0) v.FadeLeft = FadeFrames;
            }

            _partStart = _now - t;
            _partQueue.Clear();

            foreach (var clip in part.Clips)
            {
                if (clip.Frames <= 0) continue;
                var audio = ScoreClipAudioCache.Get(_archivePath, clip);
                if (audio is null) continue;
                long frames = audio.Pcm.Length / 2;
                if (frames <= 0) continue;

                long loopStart = LoopStartOf(clip, audio);
                long clipStart = (long)Math.Round(clip.FromSeconds * Rate);
                long startFrame;
                long pos;
                long fadeIn = 0;

                if (t < clipStart)
                {
                    startFrame = _now + (clipStart - t);
                    pos = 0;
                }
                else
                {
                    long into = t - clipStart;
                    if (into < frames)
                    {
                        pos = into;
                    }
                    else if (loopStart >= 0)
                    {
                        pos = loopStart + (into - frames) % Math.Max(1, frames - loopStart);
                    }
                    else
                    {
                        continue; // one-shot already ended before t
                    }

                    startFrame = _now;
                    fadeIn = FadeFrames;
                }

                var fresh = new Voice
                {
                    Clip = clip,
                    Audio = audio,
                    Start = startFrame,
                    Pos = pos,
                    LoopStart = loopStart,
                    FadeIn = fadeIn,
                    FadeInTotal = fadeIn > 0 ? fadeIn : FadeFrames,
                    ElapsedFrames = pos,
                };
                AttachAutomation(fresh);
                (fresh.FadeTarget, fresh.LinearTarget) = FadeTargetOf(clip, audio, loopStart);
                if (clip.Handle != 0) _playedHandles.Add(clip.Handle);
                _voices.Add(fresh);
            }

            if (_followSections)
            {
                int follow = NextPart(_partIndex);
                if (follow >= 0 && follow != _partIndex)
                {
                    _partQueue.Add((_partStart + (long)Math.Round(part.DurationSeconds * Rate), follow));
                }
            }
        }
    }

    /// <summary>Whether a clip (by its play-state handle) has started since the player began (story conditions).</summary>
    public bool HasPlayed(uint handle) { lock (_gate) return handle != 0 && _playedHandles.Contains(handle); }

    public void Dispose()
    {
        lock (_gate)
        {
            IsDisposed = true;
            EndOfStreamReached?.Invoke(this, EventArgs.Empty);
            _voices.Clear();
            _partQueue.Clear();
        }
    }

    private ScorePart? CurrentPart() => _partIndex >= 0 && _partIndex < _parts.Count ? _parts[_partIndex] : null;

    private bool HasNext(int index) => index + 1 < _parts.Count;

    /// <summary>The part the player goes on with from <paramref name="index"/> (-1: it stops).</summary>
    public int NextPartIndex(int index) => NextPart(index);

    private int NextPart(int index)
    {
        if (index < 0 || index >= _parts.Count) return -1;
        int follow = _parts[index].FollowIndex;
        if (follow >= 0 && follow < _parts.Count && follow != index) return follow;
        // "Plays on by itself" with no follow: the section stays (its clips loop), as in the game
        return _loopPiece && _parts.Count > 0 ? 0 : -1;
    }

    private static double SecondsPerBeat(ScorePart part) => part.Bpm > 1 ? 60.0 / part.Bpm : 0.5;
    private static double SecondsPerBar(ScorePart part) => SecondsPerBeat(part) * Math.Max(1, part.BeatsPerBar);

    private long NextEventFrame()
    {
        long next = long.MaxValue;
        foreach (var q in _partQueue) next = Math.Min(next, q.Frame);
        foreach (var v in _voices)
        {
            if (!v.Done && v.Start > _now) next = Math.Min(next, v.Start);
        }

        return next;
    }

    private void RunEvents()
    {
        for (int i = 0; i < _partQueue.Count; i++)
        {
            if (_partQueue[i].Frame > _now) continue;
            int part = _partQueue[i].Part;
            _partQueue.RemoveAt(i--);
            StartPart(part);
        }
    }

    private void StartPart(int index)
    {
        if (index < 0 || index >= _parts.Count)
        {
            return;
        }

        _partIndex = index;
        _partStart = _now;
        var keep = new HashSet<Voice>();
        foreach (var clip in _parts[index].Clips)
        {
            if (clip.Frames <= 0) continue;
            var audio = ScoreClipAudioCache.Get(_archivePath, clip);
            if (audio is null) continue;

            // the same track on the same stem goes on instead of starting again
            var voice = _voices.FirstOrDefault(v => !v.Done && v.FadeLeft < 0 && !keep.Contains(v) &&
                                                    string.Equals(v.Clip.StemName, clip.StemName, StringComparison.OrdinalIgnoreCase) &&
                                                    v.Clip.Pos == clip.Pos);
            if (voice is not null)
            {
                voice.Clip = clip;
                if (clip.Handle != 0) _playedHandles.Add(clip.Handle);
                keep.Add(voice);
                continue;
            }

            long start = _now + (long)Math.Round(clip.FromSeconds * Rate);
            long metaFadeIn = clip.FadeInMs > 0
                ? Math.Min(clip.FadeInMs * (long)Rate / 1000, Math.Max(1, audio.Pcm.Length / 4))
                : (_now > 0 ? FadeFrames : 0); // 10 ms de-click when a section switch starts a new voice
            var fresh = new Voice
            {
                Clip = clip,
                Audio = audio,
                Start = Math.Max(_now, start),
                LoopStart = LoopStartOf(clip, audio),
                FadeIn = metaFadeIn,
                FadeInTotal = metaFadeIn > 0 ? metaFadeIn : FadeFrames,
            };
            AttachAutomation(fresh);
            (fresh.FadeTarget, fresh.LinearTarget) = FadeTargetOf(clip, audio, fresh.LoopStart);
            if (clip.Handle != 0) _playedHandles.Add(clip.Handle);
            _voices.Add(fresh);
            keep.Add(fresh);
        }

        // Stems that the incoming section explicitly replaces (or starts new clips on).
        var replacedStems = new HashSet<string>(
            _parts[index].Clips.Where(c => c.Frames > 0).Select(c => c.StemName),
            StringComparer.OrdinalIgnoreCase);

        foreach (var v in _voices)
        {
            if (keep.Contains(v) || v.Done || v.FadeLeft >= 0 || v.IsHit)
            {
                continue;
            }

            // Let one-shots (e.g. VOX_FX, trailing LEAD_VOCAL / GTR_2 tails) ring out naturally
            // across a section boundary when the incoming part has no clip on that stem, matching
            // ScoreEngine.BuildTimeline. Loops and replaced stems fade out cleanly.
            if (v.LoopStart < 0 && !replacedStems.Contains(v.Clip.StemName))
            {
                continue;
            }

            long fo = v.Clip.FadeOutMs > 0
                ? Math.Max(SectionFadeFrames, v.Clip.FadeOutMs * (long)Rate / 1000)
                : SectionFadeFrames;
            v.FadeLeft = fo;
            v.FadeOutTotal = fo;
        }

        // Follow on: only a follow the data names (or the next piece part) changes the section; no follow means
        // the section stays and its clips loop. Follow off: nothing is scheduled. A queued change restarts the
        // section at its first beat, which is what the game does; it is never used for a stem's own loop.
        if (!_followSections) return;
        int follow = NextPart(index);
        if (follow >= 0 && follow != index)
        {
            long at = _now + (long)Math.Round(_parts[index].DurationSeconds * Rate);
            _partQueue.Add((at, follow));
        }
    }

    private static long LoopStartOf(ScoreClip clip, ScoreClipAudio audio)
    {
        long frames = audio.Pcm.Length / 2;
        if (!clip.IsLoop) return -1;
        long start = clip.LoopStart;
        return start > 0 && start < frames ? start : 0;
    }

    private static (float[]? Target, bool Linear) FadeTargetOf(ScoreClip clip, ScoreClipAudio audio, long loopStart)
    {
        const int fade = FadeFrames;
        if (loopStart < 0)
        {
            return (null, false);
        }

        long frames = audio.Pcm.Length / 2;
        if (loopStart > fade && frames > 2 * fade)
        {
            var target = new float[fade * 2];
            Array.Copy(audio.Pcm, (int)((loopStart - fade) * 2), target, 0, target.Length);
            return (target, false);
        }

        if (loopStart <= 0 && audio.RunIn is { Length: >= fade * 2 })
        {
            var target = new float[fade * 2];
            Array.Copy(audio.RunIn, audio.RunIn.Length - target.Length, target, 0, target.Length);
            return (target, true);
        }

        // Fallback: when a whole-track loop has no encoder run-in, equal-power crossfade the tail
        // into the opening 10 ms so the loop joint never produces a hard 0 ms cut.
        if (frames > 2 * fade)
        {
            var target = new float[fade * 2];
            Array.Copy(audio.Pcm, 0, target, 0, target.Length);
            return (target, false);
        }

        return (null, false);
    }

    private void Render(Span<float> buffer, int offset, int n, Dictionary<string, float> peaks)
    {
        bool anySolo = _stems.Values.Any(s => s.Soloed);
        foreach (var v in _voices)
        {
            if (v.Done) continue;
            long frames = v.Audio.Pcm.Length / 2;
            if (frames <= 0) { v.Done = true; continue; }
            float gain = _flatHeadroom ? ScoreTimelineDataProvider.FlatHeadroomGain : v.Clip.StemGain;
            if (!float.IsFinite(gain) || gain < 0) gain = 1f;
            bool muted = false;
            float pan = 0f;
            if (_stems.TryGetValue(v.Clip.StemName, out var stem))
            {
                gain *= stem.Gain;
                pan = stem.Pan;
                muted = stem.Muted || (anySolo && !stem.Soloed);
            }

            float gl0 = gain * (pan > 0 ? 1f - pan : 1f);
            float gr0 = gain * (pan < 0 ? 1f + pan : 1f);
            Array.Clear(_gl);
            Array.Clear(_gr);
            if (_channels == 2)
            {
                _gl[0] = gl0;
                _gr[1] = gr0;
            }
            else
            {
                float depth = _stems.TryGetValue(v.Clip.StemName, out var st2) ? st2.Depth : 0f;
                depth = Math.Clamp(depth, 0f, 1f);
                if (_channels == 6)
                {
                    float front = MathF.Cos(depth * MathF.PI / 2), back = MathF.Sin(depth * MathF.PI / 2);
                    _gl[0] = gl0 * front; _gl[4] = gl0 * back;   // L, Ls
                    _gr[1] = gr0 * front; _gr[5] = gr0 * back;   // R, Rs
                }
                else
                {
                    if (depth <= 0.5f)
                    {
                        float t = depth * 2f, a = MathF.Cos(t * MathF.PI / 2), b = MathF.Sin(t * MathF.PI / 2);
                        _gl[0] = gl0 * a; _gl[6] = gl0 * b;      // L, Ls
                        _gr[1] = gr0 * a; _gr[7] = gr0 * b;      // R, Rs
                    }
                    else
                    {
                        float t = (depth - 0.5f) * 2f, a = MathF.Cos(t * MathF.PI / 2), b = MathF.Sin(t * MathF.PI / 2);
                        _gl[6] = gl0 * a; _gl[4] = gl0 * b;      // Ls, Lb
                        _gr[7] = gr0 * a; _gr[5] = gr0 * b;      // Rs, Rb
                    }
                }
            }

            float peak = 0;
            int i = 0;
            if (v.Start > _now)
            {
                long wait = v.Start - _now;
                if (wait >= n) continue;
                i = (int)wait;
            }

            var pcm = v.Audio.Pcm;
            for (; i < n; i++)
            {
                if (v.Pos >= frames)
                {
                    if (v.LoopStart >= 0) v.Pos = v.LoopStart;
                    else { v.Done = true; break; }
                }

                float f = 1f;
                if (v.FadeIn > 0)
                {
                    f *= 1f - (float)v.FadeIn / Math.Max(1, v.FadeInTotal);
                    v.FadeIn--;
                }
                if (v.FadeLeft >= 0)
                {
                    if (v.FadeLeft == 0) { v.Done = true; break; }
                    f *= (float)v.FadeLeft / Math.Max(1, v.FadeOutTotal);
                    v.FadeLeft--;
                }
                else if (v.LoopStart < 0 && v.Clip.FadeOutMs > 0)
                {
                    long oneShotFade = Math.Min(v.Clip.FadeOutMs * (long)Rate / 1000, frames / 2);
                    if (oneShotFade > 0 && v.Pos >= frames - oneShotFade)
                    {
                        f *= Math.Max(0f, (frames - v.Pos) / (float)oneShotFade);
                    }
                }

                long src = v.Pos * 2;
                float l = pcm[src], r = pcm[src + 1];
                if (v.FadeTarget is not null && v.Pos >= frames - FadeFrames)
                {
                    int j = (int)((v.Pos - (frames - FadeFrames)) * 2);
                    if (j >= 0 && j + 1 < v.FadeTarget.Length)
                    {
                        float a = (j / 2 + 0.5f) / FadeFrames;
                        float keep = v.LinearTarget ? 1f - a : MathF.Cos(a * MathF.PI / 2);
                        float take = v.LinearTarget ? a : MathF.Sin(a * MathF.PI / 2);
                        l = l * keep + v.FadeTarget[j] * take;
                        r = r * keep + v.FadeTarget[j + 1] * take;
                    }
                }

                if (v.Filters is not null)
                {
                    for (int fi = 0; fi < v.Filters.Count; fi++)
                        v.Filters[fi].Process(ref l, ref r);
                }

                if (v.Curves is not null)
                {
                    double elapsedSec = v.ElapsedFrames / (double)Rate;
                    if ((v.DynamicLpf is not null || v.DynamicHpf is not null) && (v.ElapsedFrames & 31) == 0
                        && ScoreClipDsp.EvaluateCutoffHz(v.Curves, elapsedSec, out var lpfHz, out var hpfHz))
                    {
                        if (v.DynamicLpf is not null && lpfHz is { } lp) v.DynamicLpf.SetCutoff(lp);
                        if (v.DynamicHpf is not null && hpfHz is { } hp) v.DynamicHpf.SetCutoff(hp);
                    }
                    v.DynamicLpf?.Process(ref l, ref r);
                    v.DynamicHpf?.Process(ref l, ref r);
                    f *= ScoreClipDsp.EvaluateGainLinear(v.Curves, elapsedSec);
                }
                v.ElapsedFrames++;

                l *= f;
                r *= f;
                float p = 0;
                if (!muted)
                {
                    int k = offset + i * _channels;
                    for (int c = 0; c < _channels; c++)
                    {
                        float mixV = l * _gl[c] + r * _gr[c];
                        buffer[k + c] += mixV;
                        float av = Math.Abs(mixV);
                        if (av > p) p = av;
                    }
                }
                else
                {
                    for (int c = 0; c < _channels; c++) p = Math.Max(p, Math.Abs(l * _gl[c] + r * _gr[c]));
                }
                if (p > peak) peak = p;
                v.Pos++;
            }

            if (peak > 0 || muted)
            {
                string name = v.Clip.StemName;
                peaks.TryGetValue(name, out float old);
                peaks[name] = Math.Max(old, peak);
            }
        }

        _masterPeak = Math.Max(_masterPeak, peaks.Count == 0 ? 0 : peaks.Values.Max());
    }

    public LiveMoment Peek() => Moment(_now);
}
