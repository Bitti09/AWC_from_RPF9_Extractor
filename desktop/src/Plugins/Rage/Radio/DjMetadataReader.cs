using System.Buffers.Binary;
using Awc.Core;
using Awc.Plugin.Rage.Containers;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Hashing;
using Awc.Plugin.Rage;

namespace Awc.Plugin.Rage.Radio;

/// <summary>
/// Port of <c>radio/awc_dj.py</c>: extracts <c>0xBD</c> marker events directly from AWC containers inside
/// <c>audio.rpf</c> — specifically <c>joaat("dj")</c> talk windows and <c>joaat("intro")</c> cue-in points.
/// </summary>
public static class DjMetadataReader
{
    public const byte MarkersChunkTag = 0xBD;
    public const double SlackSeconds = 0.6;
    public const double CueMaxSeconds = 3.0;
    public const double BedQuietFloorDb = -40.0;

    public static readonly uint DjEventHash = Joaat.Hash("dj");
    public static readonly uint IntroEventHash = Joaat.Hash("intro");

    public static List<(uint EventHash, double Seconds)> ReadMarkerEvents(Stream archiveStream, long baseOffset)
    {
        var result = new List<(uint, double)>();
        archiveStream.Seek(baseOffset, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[16];
        if (ReadExact(archiveStream, hdr) < 16 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            return result;
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..8]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        uint infoEnd = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);
        if (infoEnd < 16 || infoEnd > 0x10000)
        {
            return result;
        }

        var head = new byte[infoEnd];
        hdr.CopyTo(head);
        if (ReadExact(archiveStream, head.AsSpan(16)) < infoEnd - 16)
        {
            return result;
        }

        foreach (var (start, end, step) in GetChunkPlaces(flags, count, (int)infoEnd))
        {
            for (int i = start; i < end; i += step)
            {
                if (i < 0 || i + 8 > head.Length) continue;
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(i, 8));
                byte tag = (byte)(v >> 56);
                int off = (int)(v & 0x0FFFFFFF);
                int size = (int)((v >> 28) & 0x0FFFFFFF);
                if (tag == MarkersChunkTag && size >= 16 && size <= 0x100000)
                {
                    var data = new byte[size];
                    archiveStream.Seek(baseOffset + off, SeekOrigin.Begin);
                    int got = ReadExact(archiveStream, data);
                    for (int k = 0; k <= got - 16; k += 16)
                    {
                        uint nameHash = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(k, 4));
                        uint sampleTs = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(k + 8, 4));
                        result.Add((nameHash, sampleTs / 48000.0));
                    }
                    return result;
                }
            }
        }

        return result;
    }

    public static List<(double Start, double End)> ReadDjWindows(Stream archiveStream, long baseOffset)
    {
        var times = ReadMarkerEvents(archiveStream, baseOffset)
            .Where(e => e.EventHash == DjEventHash)
            .Select(e => e.Seconds)
            .OrderBy(t => t)
            .ToList();

        var windows = new List<(double, double)>();
        for (int i = 0; i + 1 < times.Count; i += 2)
        {
            double a = Math.Round(times[i], 2);
            double b = Math.Round(times[i + 1], 2);
            if (b > a)
            {
                windows.Add((a, b));
            }
        }
        return windows;
    }

    public static double ReadCueInSeconds(Stream archiveStream, long baseOffset)
    {
        var intros = ReadMarkerEvents(archiveStream, baseOffset)
            .Where(e => e.EventHash == IntroEventHash)
            .Select(e => e.Seconds)
            .ToList();

        if (intros.Count == 0)
        {
            return 0.0;
        }

        double at = intros.Min();
        return at is >= 0.05 and <= CueMaxSeconds ? Math.Round(at, 2) : 0.0;
    }

    public static void PopulateCuesAndWindows(string rpfPath, IEnumerable<RadioStationDefinition> stations)
    {
        if (!File.Exists(rpfPath))
        {
            return;
        }

        using var fs = new FileStream(rpfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        foreach (var st in stations)
        {
            foreach (var song in st.Songs)
            {
                song.CueInSeconds = ReadCueInSeconds(fs, song.BaseOffset);
                song.DjWindows = ReadDjWindows(fs, song.BaseOffset);
            }
        }
    }

    /// <summary>
    /// Port of <c>awc_dj.quiet_floor</c>: 5th-percentile RMS dB of 50 ms windows, excluding first/last 0.3 s.
    /// </summary>
    public static double ComputeQuietFloorDb(ReadOnlySpan<short> monoPcm, int sampleRate = 8000)
    {
        int size = Math.Max(1, sampleRate / 20);
        int start = 6 * size;
        int end = monoPcm.Length - 7 * size;
        if (end < start) return -100.0;

        var levels = new List<double>();
        double denom = size * 32768.0 * 32768.0;
        for (int k = start; k <= end; k += size)
        {
            double sumSq = 0;
            for (int i = 0; i < size; i++)
            {
                double s = monoPcm[k + i];
                sumSq += s * s;
            }
            levels.Add(10.0 * Math.Log10(sumSq / denom + 1e-10));
        }

        if (levels.Count == 0) return -100.0;
        levels.Sort();
        return levels[(int)(0.05 * (levels.Count - 1))];
    }

    /// <summary>
    /// Port of <c>awc_dj.collect</c>: discovers speech containers between music banks, resolves DJ intro/outro/to_ads/to_news
    /// line names, votes station ownership, respects night-show host exclusion, and populates
    /// <see cref="RadioTrackEntry.DjIntroWindow"/>, <see cref="RadioTrackEntry.DjOutroWindow"/>,
    /// <see cref="RadioStationDefinition.DjToAds"/>, and <see cref="RadioStationDefinition.DjToNews"/>.
    /// </summary>
    public static void CollectSpeechAndWindows(
        string rpfPath,
        IReadOnlyList<AwcItem> scanItems,
        IReadOnlyList<RadioStationDefinition> stations,
        IReadOnlyDictionary<uint, HashSet<string>>? songInternalNames = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(rpfPath)) return;

        var allMusicSongs = stations
            .Where(st => st.Rules?.IsTalkRadio != true)
            .SelectMany(st => st.Songs)
            .Where(s => !s.IsDjSet && s.BaseOffset > 0)
            .ToList();
        if (allMusicSongs.Count == 0) return;

        long minBase = allMusicSongs.Min(s => s.BaseOffset);
        long maxBase = allMusicSongs.Max(s => s.BaseOffset);

        var containers = SpeechFile.FindBetweenMusic(rpfPath, scanItems, minBase, maxBase, cancellationToken);
        if (containers.Count == 0) return;

        var words = songInternalNames is not null
            ? songInternalNames.Values.SelectMany(x => x).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var allSpeechIds = containers.SelectMany(c => c.Streams).Select(s => s.Id).Distinct().ToList();
        var lines = SpeechFile.ResolveLineNames(allSpeechIds, words);

        // Build song-name -> stations map and sorted base offsets for fallback ownership
        var playsBySong = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var where = new List<(long BaseOffset, string Station)>();
        foreach (var st in stations)
        {
            if (st.Rules?.IsTalkRadio == true) continue;
            foreach (var song in st.Songs)
            {
                where.Add((song.BaseOffset, st.Name));
                if (songInternalNames is not null && songInternalNames.TryGetValue(song.StreamId & RageConstants.StreamIdMask, out var nset))
                {
                    foreach (string n in nset)
                    {
                        if (!playsBySong.TryGetValue(n, out var ss)) playsBySong[n] = ss = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        ss.Add(st.Name);
                    }
                }
            }
        }
        where.Sort((a, b) => a.BaseOffset.CompareTo(b.BaseOffset));

        var owned = new Dictionary<string, List<(AwcItem Item, AwcStreamInfo Stream)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in containers)
        {
            var votes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in c.Streams)
            {
                if (lines.TryGetValue(s.Id, out var info) && !string.IsNullOrEmpty(info.Song) && playsBySong.TryGetValue(info.Song, out var sts))
                {
                    foreach (string stName in sts) votes[stName] = votes.GetValueOrDefault(stName) + 1;
                }
            }

            string? owner = votes.Count > 0
                ? votes.OrderByDescending(kv => kv.Value).First().Key
                : where.LastOrDefault(w => w.BaseOffset < c.BaseOffset).Station;

            if (!string.IsNullOrEmpty(owner))
            {
                if (!owned.TryGetValue(owner, out var bucket)) owned[owner] = bucket = [];
                foreach (var s in c.Streams) bucket.Add((c, s));
            }
        }

        using var fs = new FileStream(rpfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var windowCache = new Dictionary<long, List<(double Start, double End)>>();

        foreach (var st in stations)
        {
            if (st.Rules?.IsTalkRadio == true || !owned.TryGetValue(st.Name, out var mine)) continue;
            var byKindSong = new Dictionary<(string Kind, string Song), List<(AwcItem Item, AwcStreamInfo Stream)>>();
            foreach (var pair in mine)
            {
                if (lines.TryGetValue(pair.Stream.Id, out var info) && !string.IsNullOrEmpty(info.Kind))
                {
                    var key = (info.Kind, info.Song.ToLowerInvariant());
                    if (!byKindSong.TryGetValue(key, out var list)) byKindSong[key] = list = [];
                    list.Add(pair);
                }
            }

            var hostedNight = new HashSet<string>(StringComparer.Ordinal);
            if (st.Rules is not null && st.Rules.Pools.ContainsKey("showintro_night"))
            {
                foreach (string cat in new[] { "music_night", "music_night2" })
                {
                    if (st.Rules.Pools.TryGetValue(cat, out var p))
                        foreach (string k in p) hostedNight.Add(k);
                }
            }

            bool anySongHasDj = false;
            foreach (var song in st.Songs)
            {
                if (!windowCache.TryGetValue(song.BaseOffset, out var wins))
                {
                    wins = ReadDjWindows(fs, song.BaseOffset);
                    windowCache[song.BaseOffset] = wins;
                }
                song.DjWindows = wins;
                if (wins.Count == 0) continue;

                var songWords = songInternalNames is not null && songInternalNames.TryGetValue(song.StreamId & RageConstants.StreamIdMask, out var sw)
                    ? sw
                    : [];

                for (int wi = 0; wi < Math.Min(2, wins.Count); wi++)
                {
                    string kind = wi == 0 ? "intro" : "outro";
                    var (wStart, wEnd) = wins[wi];
                    double room = wEnd - wStart + SlackSeconds;

                    var own = songWords.SelectMany(n => byKindSong.GetValueOrDefault((kind, n.ToLowerInvariant())) ?? []).ToList();
                    var general = hostedNight.Contains(song.Key) ? [] : (byKindSong.GetValueOrDefault((kind, string.Empty)) ?? []);

                    var fit = own.Where(x => x.Stream.Seconds <= room).ToList();
                    if (fit.Count == 0) fit = general.Where(x => x.Stream.Seconds <= room).ToList();
                    if (fit.Count == 0) continue;

                    fit.Sort((a, b) =>
                    {
                        int c = a.Item.BaseOffset.CompareTo(b.Item.BaseOffset);
                        return c != 0 ? c : a.Stream.Index.CompareTo(b.Stream.Index);
                    });

                    var dl = new DjWindowLines
                    {
                        StartSeconds = wStart,
                        EndSeconds = wEnd,
                        Lines = fit.Select(x => new DjSpeechClip(x.Item.BaseOffset, x.Stream.Index, x.Stream.Seconds, x.Stream.Headroom)).ToList(),
                    };
                    if (wi == 0) song.DjIntroWindow = dl;
                    else song.DjOutroWindow = dl;
                    anySongHasDj = true;
                }
            }

            if (anySongHasDj)
            {
                if (st.Adverts.Count > 0 && byKindSong.TryGetValue(("to_ads", string.Empty), out var toAds))
                {
                    st.DjToAds = toAds
                        .OrderBy(x => x.Item.BaseOffset).ThenBy(x => x.Stream.Index)
                        .Select(x => new DjSpeechClip(x.Item.BaseOffset, x.Stream.Index, x.Stream.Seconds, x.Stream.Headroom))
                        .ToList();
                }
                if (st.HasNews && byKindSong.TryGetValue(("to_news", string.Empty), out var toNews))
                {
                    st.DjToNews = toNews
                        .OrderBy(x => x.Item.BaseOffset).ThenBy(x => x.Stream.Index)
                        .Select(x => new DjSpeechClip(x.Item.BaseOffset, x.Stream.Index, x.Stream.Seconds, x.Stream.Headroom))
                        .ToList();
                }
            }
        }
    }

    private static IEnumerable<(int Start, int End, int Step)> GetChunkPlaces(ushort flags, uint count, int infoOff)
    {
        yield return (0x10, infoOff - 7, 4);
        if ((flags & 0xFF) == AwcFile.MusicFlags && (count & 1) == 1)
        {
            yield return (20 + 10 * (int)count, infoOff - 7, 8);
        }
    }

    private static int ReadExact(Stream s, Span<byte> buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf[total..]);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
