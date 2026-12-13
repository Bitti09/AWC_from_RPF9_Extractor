using System.Collections.Concurrent;
using Awc.Core.Score;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.Models;

namespace Awc.Audio;

/// <summary>
/// Represents one named stem lane inside a <see cref="ScoreTimelineDataProvider"/> that can be muted/unmuted live.
/// </summary>
public sealed class ScoreStemLane
{
    private int _enabled = 1;
    private float _gain = 1.0f;
    public string Name { get; }
    internal float[] InterleavedPcm { get; }

    public bool IsEnabled
    {
        get => Volatile.Read(ref _enabled) != 0;
        set => Volatile.Write(ref _enabled, value ? 1 : 0);
    }

    /// <summary>The live fader of this stem (linear, 1 = as mixed from the metadata).</summary>
    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 0.0f, 4.0f));
    }

    internal ScoreStemLane(string name, float[] interleavedPcm)
    {
        Name = name;
        InterleavedPcm = interleavedPcm;
    }
}

/// <summary>
/// The interactive score assembled and mixed from the catalog, following SparkIV's music player where the
/// static timeline allows it:
/// <list type="bullet">
/// <item>Places clips along <see cref="ScoreEngine.BuildTimeline"/> (contiguous polymetric loops coalesce).</item>
/// <item>Honours the stems' mix levels from the music chunk (catalog <c>StemGain</c>), or a flat -6 dB when asked.</item>
/// <item>Cuts the encoder's run-in in front of a score track; loops fade into it (whole track) or into the 10 ms
/// before the AWC loop start (an intro, then the looped part), as SparkIV does.</item>
/// <item>Fades a clip out over 10 ms when a later part replaces it on the same stem (SparkIV's section change).</item>
/// <item>Applies per-clip <c>fade_in_ms</c> ramps and a 5 ms de-click fade-out when a clip is cut mid-waveform.</item>
/// <item>Keeps the 0.95 (-0.45 dBFS) stereo-linked safety ceiling limiter and trims trailing silence.</item>
/// </list>
/// Decoding runs on several cores and a byte-capped cache keeps the clips of earlier pieces.
/// </summary>
public sealed class ScoreTimelineDataProvider : ISoundDataProvider
{
    private const int Rate = AudioPipelineConfig.DefaultSampleRate; // 48000
    private const int FadeOutFrames = 240;                          // 5 ms de-click fade when a clip is cut
    private const int LoopFadeFrames = 480;                         // 10 ms fade at a loop / section change
    private const int StreamedOpusRunIn = 1920;                     // samples in front of a score track (SparkIV)
    private const float CeilingLimit = 0.95f;                       // -0.45 dBFS ceiling
    private const float QuietThreshold = 64f / 32768f;              // matches awc_score.py QUIET = 64
    private const double TailSeconds = 1.5;                         // matches awc_score.py TAIL = 1.5s

    /// <summary>SparkIV's flat stem headroom (0.5 = -6 dB), used when the setting asks for it.</summary>
    public const float FlatHeadroomGain = 0.501187f;                // 10^(-6/20)

    private readonly List<ScoreStemLane> _lanes;
    private readonly Lock _sync = new();
    private int _positionSamples;
    private bool _eofFired;

    public IReadOnlyList<ScoreStemLane> Lanes => _lanes;
    public int Position => Volatile.Read(ref _positionSamples);
    public int Length { get; }
    public bool CanSeek => true;
    public SampleFormat SampleFormat => SampleFormat.F32;
    public int SampleRate => Rate;
    public bool IsDisposed { get; private set; }
    public SoundFormatInfo? FormatInfo { get; } = new() { SampleRate = Rate, ChannelCount = 2 };

    public event EventHandler<EventArgs>? EndOfStreamReached;
    public event EventHandler<PositionChangedEventArgs>? PositionChanged;

    /// <param name="flatHeadroom">Use SparkIV's flat -6 dB per stem instead of the stems' own mix levels.</param>
    public ScoreTimelineDataProvider(string archivePath, ScorePiece piece, CancellationToken cancellationToken = default, bool flatHeadroom = false)
    {
        var (placed, totalSec) = ScoreEngine.BuildTimeline(piece.Parts);
        if (placed.Count == 0 || totalSec <= 0.0)
        {
            _lanes = [];
            Length = 0;
            return;
        }

        int totalFrames = Math.Max(1, (int)Math.Ceiling(totalSec * Rate));

        // 1. Decode each unique clip once into stereo float PCM, on several cores (SparkIV: cores - 2),
        //    from the cache when an earlier piece already decoded it. A score track can carry the encoder's
        //    run-in in front; DecodeClip cuts it and keeps the 20 ms for the loop joint.
        var decodedByPos = DecodeClips(archivePath, placed.Select(p => p.Clip).DistinctBy(c => c.Pos).ToList(), cancellationToken);

        // 2. Group placed clips into named stem lanes (exact sample placement + loop tiling + fades).
        var laneDict = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var laneOrder = new List<string>();
        var laneLast = new Dictionary<string, (int End, long Pos)>(StringComparer.OrdinalIgnoreCase);
        int lastSoundFrame = 0;

        foreach (var item in placed.OrderBy(x => x.BeginSeconds))
        {
            if (!decodedByPos.TryGetValue(item.Clip.Pos, out var decoded) || decoded.Pcm.Length < 2) continue;
            var src = decoded.Pcm;

            string stemName = string.IsNullOrWhiteSpace(item.Clip.StemName) ? "STEM" : item.Clip.StemName;
            if (!laneDict.TryGetValue(stemName, out var dst))
            {
                dst = new float[totalFrames * 2];
                laneDict[stemName] = dst;
                laneOrder.Add(stemName);
            }

            int firstFrame = Math.Max(0, (int)Math.Round(item.BeginSeconds * Rate));
            int wantFrames = Math.Max(0, (int)Math.Round(item.LengthSeconds * Rate));
            if (firstFrame >= totalFrames || wantFrames <= 0) continue;
            wantFrames = Math.Min(wantFrames, totalFrames - firstFrame);

            int srcFrames = src.Length / 2;
            if (srcFrames <= 0) continue;

            int renderFrames;
            bool cutMidWaveform;
            if (item.Clip.IsLoop)
            {
                renderFrames = wantFrames;
                int cycle = LoopCycleFrames(item.Clip, srcFrames);
                int rem = wantFrames % cycle;
                cutMidWaveform = Math.Min(rem, cycle - rem) > 480;
            }
            else
            {
                renderFrames = Math.Min(wantFrames, srcFrames);
                cutMidWaveform = (srcFrames - renderFrames) > 480;
            }

            int fadeInFrames = item.Clip.FadeInMs > 0
                ? Math.Min((int)(item.Clip.FadeInMs * (long)Rate / 1000), renderFrames / 2)
                : 0;
            int fadeOutFrames = cutMidWaveform ? Math.Min(FadeOutFrames, renderFrames) : 0;
            int fadeOutStart = renderFrames - fadeOutFrames;

            // The stem's mix level from the music chunk (10^(dB/20)); without a level the gain is 1. The flat
            // setting replaces it with SparkIV's -6 dB. The clip's own AWC headroom is in the decoded audio.
            float stemGain = flatHeadroom ? FlatHeadroomGain : item.Clip.StemGain;
            if (!float.IsFinite(stemGain) || stemGain < 0f) stemGain = 1.0f;

            // A new clip on the same stem that starts where the previous one ended: fade the previous out over
            // 10 ms (SparkIV's section change; the new clip keeps its own level).
            if (laneLast.TryGetValue(stemName, out var last) && Math.Abs(last.End - firstFrame) <= 1 && last.Pos != item.Clip.Pos)
            {
                FadeLaneOut(dst, firstFrame, LoopFadeFrames);
            }

            var (loopStart, fadeTarget, linearTarget) = LoopFadeFor(item.Clip, src, srcFrames, decoded.RunIn);

            for (int f = 0; f < renderFrames; f++)
            {
                int phase = LoopPhase(item.Clip, f, srcFrames, loopStart);
                int srcIdx = phase * 2;
                float l = src[srcIdx];
                float r = src[srcIdx + 1];

                if (fadeTarget is not null && phase >= srcFrames - LoopFadeFrames)
                {
                    int j = (phase - (srcFrames - LoopFadeFrames)) * 2;
                    if (j >= 0 && j + 1 < fadeTarget.Length)
                    {
                        float a = (j / 2 + 0.5f) / LoopFadeFrames;
                        float keep = linearTarget ? 1.0f - a : MathF.Cos(a * MathF.PI / 2);
                        float take = linearTarget ? a : MathF.Sin(a * MathF.PI / 2);
                        l = l * keep + fadeTarget[j] * take;
                        r = r * keep + fadeTarget[j + 1] * take;
                    }
                }

                float g = stemGain;
                if (fadeInFrames > 0 && f < fadeInFrames)
                {
                    g *= f / (float)fadeInFrames;
                }
                if (fadeOutFrames > 0 && f >= fadeOutStart)
                {
                    g *= 1.0f - (f - fadeOutStart + 1) / (float)fadeOutFrames;
                }

                l *= g;
                r *= g;

                int dstIdx = (firstFrame + f) * 2;
                dst[dstIdx] += l;
                dst[dstIdx + 1] += r;

                if (MathF.Abs(l) > QuietThreshold || MathF.Abs(r) > QuietThreshold)
                {
                    int framePos = firstFrame + f + 1;
                    if (framePos > lastSoundFrame) lastSoundFrame = framePos;
                }
            }

            laneLast[stemName] = (firstFrame + renderFrames, item.Clip.Pos);
        }

        // 3. Trim trailing silence (matching awc_score.py: min(total, max(1.0s, sound + 1.0s)))
        int trimmedFrames = lastSoundFrame > 0
            ? Math.Min(totalFrames, Math.Max(Rate, lastSoundFrame + (int)(TailSeconds * Rate)))
            : totalFrames;

        _lanes = new List<ScoreStemLane>(laneOrder.Count);
        foreach (string name in laneOrder)
        {
            var buf = laneDict[name];
            if (trimmedFrames * 2 < buf.Length)
            {
                Array.Resize(ref buf, trimmedFrames * 2);
            }
            _lanes.Add(new ScoreStemLane(name, buf));
        }

        Length = trimmedFrames * 2;
    }

    /// <summary>The frames a looping clip repeats over: the whole track (loop start 0/none) or from the loop start.</summary>
    private static int LoopCycleFrames(ScoreClip clip, int srcFrames)
    {
        int start = (int)Math.Clamp(clip.LoopStart, -1, srcFrames);
        return start > 0 ? srcFrames - start : srcFrames;
    }

    /// <summary>Where in the track an output frame of a looping clip reads (intro once, then from the loop start).</summary>
    public static int LoopPhase(ScoreClip clip, int frame, int srcFrames, int loopStart)
    {
        if (!clip.IsLoop) return frame;
        if (loopStart > 0 && loopStart < srcFrames)
        {
            if (frame < srcFrames) return frame;
            return loopStart + (int)((frame - srcFrames) % (srcFrames - loopStart));
        }

        return frame % srcFrames;
    }

    /// <summary>
    /// The 10 ms a loop's end fades into: the run-in's last 10 ms when the whole track loops (linear, the same
    /// sound as the track's end, as SparkIV), else the 10 ms before the AWC loop start (equal power).
    /// </summary>
    private static (int LoopStart, float[]? Target, bool Linear) LoopFadeFor(ScoreClip clip, float[] src, int srcFrames, float[]? runIn)
    {
        if (!clip.IsLoop)
        {
            return (-1, null, false);
        }

        int start = (int)Math.Clamp(clip.LoopStart, -1, srcFrames);
        if (start > LoopFadeFrames && srcFrames > 2 * LoopFadeFrames)
        {
            var target = new float[LoopFadeFrames * 2];
            Array.Copy(src, (start - LoopFadeFrames) * 2, target, 0, target.Length);
            return (start, target, false);
        }

        if (start <= 0 && runIn is { Length: >= LoopFadeFrames * 2 })
        {
            var target = new float[LoopFadeFrames * 2];
            Array.Copy(runIn, runIn.Length - target.Length, target, 0, target.Length);
            return (0, target, true);
        }

        return (start, null, false);
    }

    /// <summary>SparkIV's <c>TrimOpusAuto</c>: cut the encoder's run-in (1920+ frames) in front of a score track.</summary>
    /// <returns>The run-in (stereo, up to 960 frames), or null when the track has none.</returns>
    public static float[]? SplitRunIn(ref float[] pcm, long expectedFrames)
    {
        long expected = Math.Min(expectedFrames, int.MaxValue / 2);
        if (expected <= 0)
        {
            return null;
        }

        int targetSamples = (int)expected * 2;
        int decodedFrames = pcm.Length / 2;
        int extra = decodedFrames - (int)expected;

        if (extra < StreamedOpusRunIn)
        {
            if (pcm.Length != targetSamples)
            {
                Array.Resize(ref pcm, targetSamples);
            }

            return null;
        }

        int take = Math.Min(960, extra);
        var runIn = new float[take * 2];
        Array.Copy(pcm, (extra - take) * 2, runIn, 0, take * 2);
        var track = new float[targetSamples];
        Array.Copy(pcm, extra * 2, track, 0, track.Length);
        pcm = track;
        return runIn;
    }

    /// <summary>The decoded/trimmed audio of a clip plus its run-in, from the cache when possible.</summary>
    internal sealed record DecodedClip(float[] Pcm, float[]? RunIn);

    private static Dictionary<long, DecodedClip> DecodeClips(string archivePath, List<ScoreClip> clips, CancellationToken ct)
    {
        var outp = new ConcurrentDictionary<long, DecodedClip>();
        int threads = Math.Clamp(Environment.ProcessorCount - 2, 1, 6);
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct };
        Parallel.ForEach(clips, options, clip =>
        {
            if (ClipCache.TryGet(clip, out var cached))
            {
                outp[clip.Pos] = cached;
                return;
            }

            var decoded = DecodeClip(archivePath, clip, ct);
            if (decoded is not null)
            {
                ClipCache.Set(clip, decoded);
                outp[clip.Pos] = decoded;
            }
        });
        return new Dictionary<long, DecodedClip>(outp);
    }

    private static DecodedClip? DecodeClip(string archivePath, ScoreClip clip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var pkt = new RawBankOpusPacketSource(archivePath, clip.Pos, clip.Size, clip.Channels, clip.Headroom, applyHeadroom: true);
        using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
        var pcm = new float[prov.Length];
        int filled = 0;
        while (filled < pcm.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n = prov.ReadBytes(pcm.AsSpan(filled));
            if (n <= 0) break;
            filled += n;
        }
        if (filled < pcm.Length)
        {
            Array.Resize(ref pcm, filled);
        }

        // Truncate/pad to the exact Clip.Frames from chunk 0x76 so loops never drift (awc_score.py:976-977),
        // but keep a run-in that sits in front of the track apart from it.
        var runIn = clip.Frames > 0 ? SplitRunIn(ref pcm, clip.Frames) : null;
        return new DecodedClip(pcm, runIn);
    }

    /// <summary>Fades the last <paramref name="frames"/> frames before <paramref name="endFrame"/> of a lane to silence.</summary>
    private static void FadeLaneOut(float[] lane, int endFrame, int frames)
    {
        int start = Math.Max(0, endFrame - frames);
        int n = endFrame - start;
        for (int i = 0; i < n; i++)
        {
            float g = (n - i) / (float)n;
            int idx = (start + i) * 2;
            lane[idx] *= g;
            lane[idx + 1] *= g;
        }
    }

    /// <summary>A byte-capped LRU of decoded clips shared by the pieces of a session (SparkIV's ScoreAudio cache).</summary>
    private static class ClipCache
    {
        private const long MaxBytes = 384L * 1024 * 1024;
        private readonly record struct Key(long Pos, long Size, long Frames, int Channels, short Headroom);

        private static readonly Lock Gate = new();
        private static readonly Dictionary<Key, LinkedListNode<(Key Key, DecodedClip Value)>> Map = [];
        private static readonly LinkedList<(Key Key, DecodedClip Value)> Lru = [];
        private static long _bytes;

        public static bool TryGet(ScoreClip clip, out DecodedClip value)
        {
            var key = new Key(clip.Pos, clip.Size, clip.Frames, clip.Channels, clip.Headroom);
            lock (Gate)
            {
                if (Map.TryGetValue(key, out var node))
                {
                    Lru.Remove(node);
                    Lru.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }

            value = null!;
            return false;
        }

        public static void Set(ScoreClip clip, DecodedClip value)
        {
            var key = new Key(clip.Pos, clip.Size, clip.Frames, clip.Channels, clip.Headroom);
            long bytes = value.Pcm.LongLength * sizeof(float) + (value.RunIn?.LongLength ?? 0) * sizeof(float);
            lock (Gate)
            {
                if (Map.TryGetValue(key, out var existing))
                {
                    Lru.Remove(existing);
                    _bytes -= existing.Value.Value.Pcm.LongLength * sizeof(float) + (existing.Value.Value.RunIn?.LongLength ?? 0) * sizeof(float);
                    Map.Remove(key);
                }

                var node = Lru.AddFirst((key, value));
                Map[key] = node;
                _bytes += bytes;
                while (_bytes > MaxBytes && Lru.Count > 1)
                {
                    var last = Lru.Last!;
                    Lru.RemoveLast();
                    Map.Remove(last.Value.Key);
                    _bytes -= last.Value.Value.Pcm.LongLength * sizeof(float) + (last.Value.Value.RunIn?.LongLength ?? 0) * sizeof(float);
                }
            }
        }
    }

    public int ReadBytes(Span<float> buffer)
    {
        lock (_sync)
        {
            if (IsDisposed || _positionSamples >= Length)
            {
                if (!_eofFired)
                {
                    _eofFired = true;
                    EndOfStreamReached?.Invoke(this, EventArgs.Empty);
                }
                return 0;
            }

            int avail = Math.Min(buffer.Length & ~1, Length - _positionSamples);
            if (avail <= 0) return 0;

            buffer[..avail].Clear();
            int start = _positionSamples;

            foreach (var lane in _lanes)
            {
                if (!lane.IsEnabled) continue;
                var src = lane.InterleavedPcm;
                int count = Math.Min(avail, src.Length - start);
                float gain = lane.Gain;
                for (int i = 0; i < count; i++)
                {
                    buffer[i] += src[start + i] * gain;
                }
            }

            // The stems' levels are in the lanes; only the 0.95 (-0.45 dBFS) safety ceiling keeps a dense sum
            // from clipping.
            for (int i = 0; i < avail; i++)
            {
                float v = buffer[i];
                if (v > CeilingLimit)
                {
                    v = CeilingLimit + (1.0f - CeilingLimit) * MathF.Tanh((v - CeilingLimit) / (1.0f - CeilingLimit));
                }
                else if (v < -CeilingLimit)
                {
                    v = -CeilingLimit - (1.0f - CeilingLimit) * MathF.Tanh((-v - CeilingLimit) / (1.0f - CeilingLimit));
                }
                buffer[i] = v;
            }

            _positionSamples += avail;
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_positionSamples));
            return avail;
        }
    }

    public void Seek(int offset)
    {
        lock (_sync)
        {
            _positionSamples = Math.Clamp(offset & ~1, 0, Length);
            _eofFired = false;
            PositionChanged?.Invoke(this, new PositionChangedEventArgs(_positionSamples));
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            IsDisposed = true;
            _lanes.Clear();
        }
    }
}
