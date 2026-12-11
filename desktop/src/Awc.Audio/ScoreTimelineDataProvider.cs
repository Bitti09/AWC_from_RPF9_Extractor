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
    public string Name { get; }
    internal float[] InterleavedPcm { get; }

    public bool IsEnabled
    {
        get => Volatile.Read(ref _enabled) != 0;
        set => Volatile.Write(ref _enabled, value ? 1 : 0);
    }

    internal ScoreStemLane(string name, float[] interleavedPcm)
    {
        Name = name;
        InterleavedPcm = interleavedPcm;
    }
}

/// <summary>
/// Exact 1:1 port of <c>extractor/awc_score.py</c> interactive score assembly and mixing:
/// <list type="bullet">
/// <item>Places clips along <see cref="ScoreEngine.BuildTimeline"/> (with contiguous polymetric loop coalescing).</item>
/// <item>Tiles loops seamlessly and applies per-clip <c>fade_in_ms</c> ramps.</item>
/// <item>Applies a 5 ms (240-frame) de-click fade-out whenever a loop or one-shot is cut mid-waveform (no hard cuts).</item>
/// <item>Applies -3 dB headroom scaling and a 0.95 (-0.45 dBFS) safety ceiling limiter.</item>
/// <item>Trims trailing silence past the last non-silent sample + 1.0 s tail.</item>
/// </list>
/// </summary>
public sealed class ScoreTimelineDataProvider : ISoundDataProvider
{
    private const int Rate = AudioPipelineConfig.DefaultSampleRate; // 48000
    private const int FadeOutFrames = 240;                          // 5 ms de-click fade
    private const float Minus3DbGain = 0.70794578f;                 // 10^(-3/20)
    private const float CeilingLimit = 0.95f;                       // -0.45 dBFS ceiling
    private const float QuietThreshold = 64f / 32768f;              // matches awc_score.py QUIET = 64
    private const double TailSeconds = 1.5;                         // matches awc_score.py TAIL = 1.5s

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

    public ScoreTimelineDataProvider(string archivePath, ScorePiece piece, CancellationToken cancellationToken = default)
    {
        var (placed, totalSec) = ScoreEngine.BuildTimeline(piece.Parts);
        if (placed.Count == 0 || totalSec <= 0.0)
        {
            _lanes = [];
            Length = 0;
            return;
        }

        int totalFrames = Math.Max(1, (int)Math.Ceiling(totalSec * Rate));

        // 1. Decode each unique clip source once into stereo float PCM (with signed i16 headroom gain applied)
        var decodedByPos = new Dictionary<long, float[]>();
        foreach (var p in placed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long pos = p.Clip.Pos;
            if (decodedByPos.ContainsKey(pos)) continue;

            using var pkt = new RawBankOpusPacketSource(archivePath, pos, p.Clip.Size, p.Clip.Channels, p.Clip.Headroom, applyHeadroom: true);
            using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
            int expectedSamples = prov.Length;
            var pcm = new float[expectedSamples];
            int filled = 0;
            while (filled < pcm.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int n = prov.ReadBytes(pcm.AsSpan(filled));
                if (n <= 0) break;
                filled += n;
            }
            if (filled < pcm.Length)
            {
                Array.Resize(ref pcm, filled);
            }
            // Match awc_score.py:976-977: truncate/pad to exact Clip.Frames from chunk 0x76 so loops never drift
            if (p.Clip.Frames > 0)
            {
                int targetSamples = checked((int)p.Clip.Frames * 2);
                if (pcm.Length != targetSamples)
                {
                    Array.Resize(ref pcm, targetSamples);
                }
            }
            decodedByPos[pos] = pcm;
        }

        // 2. Group placed clips into named stem lanes (exact sample placement + loop tiling + de-click fades)
        var laneDict = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var laneOrder = new List<string>();
        int lastSoundFrame = 0;

        foreach (var item in placed.OrderBy(x => x.BeginSeconds))
        {
            if (!decodedByPos.TryGetValue(item.Clip.Pos, out var src) || src.Length < 2) continue;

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
                int rem = wantFrames % srcFrames;
                cutMidWaveform = Math.Min(rem, srcFrames - rem) > 480;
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

            for (int f = 0; f < renderFrames; f++)
            {
                int srcIdx = (item.Clip.IsLoop ? (f % srcFrames) : f) * 2;
                float l = src[srcIdx];
                float r = src[srcIdx + 1];

                float g = 1.0f;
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
                for (int i = 0; i < count; i++)
                {
                    buffer[i] += src[start + i];
                }
            }

            // -3 dB headroom + 0.95 (-0.45 dBFS) safety ceiling limiter (exact port of awc_score.py)
            for (int i = 0; i < avail; i++)
            {
                float v = buffer[i] * Minus3DbGain;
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
