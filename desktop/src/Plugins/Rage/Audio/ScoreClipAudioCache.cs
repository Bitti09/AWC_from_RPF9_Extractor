using Awc.Core.Games;
using Awc.Plugin.Rage.Score;
using Awc.Audio;

namespace Awc.Plugin.Rage.Audio;

/// <summary>The decoded/trimmed audio of a score clip plus the run-in that sits in front of its track.</summary>
public sealed record ScoreClipAudio(float[] Pcm, float[]? RunIn)
{
    /// <summary>SparkIV's <c>TrimOpusAuto</c>: cut the encoder's run-in (1920+ frames) in front of a score track.</summary>
    /// <returns>The run-in (stereo, up to 960 frames), or null when the track has none.</returns>
    public static float[]? SplitRunIn(ref float[] pcm, long expectedFrames)
    {
        const int streamedOpusRunIn = 1920;
        long expected = Math.Min(expectedFrames, int.MaxValue / 2);
        if (expected <= 0)
        {
            return null;
        }

        int targetSamples = (int)expected * 2;
        int decodedFrames = pcm.Length / 2;
        int extra = decodedFrames - (int)expected;

        if (extra < streamedOpusRunIn)
        {
            // Never pad a short decode with trailing digital silence (causes an audible gap on every loop wrap).
            if (pcm.Length > targetSamples)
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
}

/// <summary>
/// Decodes score clips to stereo float PCM and keeps them in a byte-capped LRU shared by the score timeline and
/// the live player (SparkIV's <c>ScoreAudio</c>). Decoding applies the clip's AWC headroom and cuts its run-in.
/// </summary>
public static class ScoreClipAudioCache
{
    private const long MaxBytes = 384L * 1024 * 1024;
    private readonly record struct Key(long Pos, long Size, long Frames, int Channels, short Headroom);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<Key, LinkedListNode<(Key Key, ScoreClipAudio Value)>> Map = [];
    private static readonly LinkedList<(Key Key, ScoreClipAudio Value)> Lru = [];
    private static long _bytes;

    public static ScoreClipAudio? Get(string archivePath, ScoreClip clip, CancellationToken ct = default)
    {
        var key = new Key(clip.Pos, clip.Size, clip.Frames, clip.Channels, clip.Headroom);
        lock (Gate)
        {
            if (Map.TryGetValue(key, out var node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                return node.Value.Value;
            }
        }

        var decoded = Decode(archivePath, clip, ct);
        if (decoded is null)
        {
            return null;
        }

        Set(key, decoded);
        return decoded;
    }

    /// <summary>Decodes the clips of a section on several cores before a change is started (SparkIV: Prefetch).</summary>
    public static void Prefetch(string archivePath, IEnumerable<ScoreClip> clips, CancellationToken ct = default)
    {
        int threads = Math.Clamp(Environment.ProcessorCount - 2, 1, 6);
        Parallel.ForEach(clips.DistinctBy(c => c.Pos), new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct },
            clip => Get(archivePath, clip, ct));
    }

    private static ScoreClipAudio? Decode(string archivePath, ScoreClip clip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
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
            var runIn = clip.Frames > 0 ? ScoreClipAudio.SplitRunIn(ref pcm, clip.Frames) : null;
            return new ScoreClipAudio(pcm, runIn);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void Set(Key key, ScoreClipAudio value)
    {
        long bytes = value.Pcm.LongLength * sizeof(float) + (value.RunIn?.LongLength ?? 0) * sizeof(float);
        lock (Gate)
        {
            if (Map.TryGetValue(key, out var existing))
            {
                Lru.Remove(existing);
                _bytes -= BytesOf(existing.Value.Value);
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
                _bytes -= BytesOf(last.Value.Value);
            }
        }
    }

    private static long BytesOf(ScoreClipAudio value) =>
        value.Pcm.LongLength * sizeof(float) + (value.RunIn?.LongLength ?? 0) * sizeof(float);
}
