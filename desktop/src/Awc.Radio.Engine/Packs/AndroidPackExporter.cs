using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Awc.Audio;
using Awc.Plugin.Rage.Containers;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Core.Json;
using Awc.Plugin.Rage.Mission;
using Awc.Plugin.Rage.Score;
using Awc.Core.Storage;
using Awc.Plugin.Rage.Textures;
using Awc.Core.Audio;
using Awc.Plugin.Rage.Audio;

namespace Awc.Radio.Engine.Packs;

/// <summary>
/// One pack the exporter would write, with its Python-compatible signature state
/// (<c>new</c> / <c>changed</c> / <c>up to date</c>) for the selective export UI.
/// </summary>
public sealed record PackDescriptor(
    string Id,
    string Name,
    string Kind,
    string FileName,
    string Signature,
    string Status,
    int ItemCount,
    double EstimatedMb);

/// <summary>
/// Exact port of <c>radio/awc_android.py</c>: one <c>AWCPACK1</c> file per station, podcast, playlist,
/// the shared news, and per score group. Byte-compatible with the Python exporter: same track keys
/// (<c>track_key</c>), manifest schema (<c>station_entry</c>), signature fingerprints (<c>signature</c>),
/// file names (<c>pack_file</c>) and skip-if-current logic (<c>plan</c>). FFmpeg is used only for the
/// recordings Python renders with it (multi-layer <c>stems</c>, <c>cut</c> mixes, multi-layer score
/// copies) and for the optional clean re-wrap of extracted tracks — never in playback.
/// </summary>
public static class AndroidPackExporter
{
    private const int Version = 1;
    /// <summary>
    /// Python <c>RADIO_AUDIO</c>: raise when radio/podcast/news audio extraction changes, so every pack is made anew.
    /// 3: the extraction carries the AWC headroom in the OpusHead output gain (as Python's 2 already did).
    /// </summary>
    private const int RadioAudio = 3;
    private const int ScoreMix = 9;
    private const double ScoreMin = 0.0;
    private const string NewsName = "News";
    private const string AlbumName = "Grand Theft Auto VI: The Album";
    private const int Rate = 48000;

    private static readonly IReadOnlyDictionary<string, string> ScoreNames = new Dictionary<string, string>
    {
        ["openworld"] = "Open World",
        ["mission"] = "Missions",
        ["compound"] = "Compounds",
        ["activity"] = "Activities",
        ["places"] = "Places",
        ["menu"] = "Menu and Loading Screens",
    };

    private enum PackKind { Station, Podcast, Playlist, News, Score }

    private sealed class PackJob
    {
        public string Name = string.Empty;
        public PackKind Kind;
        public string PackPath = string.Empty;
        public string Sig = string.Empty;
        public string State = "new"; // "new" | "changed" | "current"
        public RadioStationDefinition? Station;
        public PodcastDefinition? Podcast;
        public List<RadioTrackEntry>? Tracks; // playlist / news
        public string? ScoreGroup;
        public List<ScorePiece>? Pieces;
    }

    public const string AlbumDisplayName = AlbumName;

    private static string JobId(PackJob job) => $"{job.Kind.ToString().ToLowerInvariant()}:{job.Name}";

    /// <summary>
    /// Lists every pack <see cref="ExportAll"/> would consider, with the same signature/skip logic,
    /// so the UI can show new / changed / up-to-date state and let the user pick packs.
    /// </summary>
    public static List<PackDescriptor> InspectPacks(
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        string rpfPath = "")
    {
        var list = new List<PackDescriptor>();
        string outDir = string.IsNullOrWhiteSpace(outputDirectory) ? Path.GetTempPath() : outputDirectory;
        foreach (var job in BuildJobs(rpfPath, index, scoreCache, outDir, FfmpegLocator.FindFfmpeg()))
        {
            double seconds = job.Kind switch
            {
                PackKind.Station => AllStationTracks(job.Station!).Sum(t => t.DurationSeconds),
                PackKind.Podcast => job.Podcast!.Episodes.Sum(t => t.DurationSeconds),
                PackKind.Score => job.Pieces!.Sum(p => p.DurationSeconds),
                _ => job.Tracks!.Sum(t => t.DurationSeconds),
            };
            // Opus music runs at roughly 128-160 kbit/s; score packs hold several stems per piece.
            double bytesPerSecond = job.Kind == PackKind.Score ? 20_000 : 16_000;
            string state = string.IsNullOrWhiteSpace(outputDirectory) ? "new" : job.State;
            list.Add(new PackDescriptor(
                JobId(job),
                job.Name,
                job.Kind.ToString().ToLowerInvariant(),
                Path.GetFileName(job.PackPath),
                job.Sig,
                state == "current" ? "up to date" : state,
                JobUnitCount(job),
                Math.Round(seconds * bytesPerSecond / (1024.0 * 1024.0), 1)));
        }

        return list;
    }

    public static int ExportAll(
        string rpfPath,
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        AppPaths? paths = null,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? selectedPackIds = null)
    {
        paths ??= AppPaths.Default;
        if (!Directory.Exists(outputDirectory))
        {
            // Parity test: the local exporter creates the pack output folder instead of failing.
            Directory.CreateDirectory(outputDirectory);
        }

        string? ffmpeg = FfmpegLocator.FindFfmpeg();
        var jobs = BuildJobs(rpfPath, index, scoreCache, outputDirectory, ffmpeg);
        // An explicitly selected pack is rewritten even when its signature is current.
        var write = selectedPackIds is null
            ? jobs.Where(j => j.State != "current").ToList()
            : jobs.Where(j => selectedPackIds.Contains(JobId(j))).ToList();
        if (write.Count == 0)
        {
            onProgress?.Invoke(1.0, string.Empty);
            return 0;
        }

        int total = write.Sum(j => JobUnitCount(j));
        int done = 0;
        int written = 0;

        // Parse score automation (T112/T17 curves & T114 filters) once across all score packs.
        var sharedAutomation = write.Any(j => j.Kind == PackKind.Score)
            ? LoadScoreAutomation(rpfPath)
            : (Curves: null, Filters: null);

        int maxWorkers = write.Count <= 1 ? 1 : Math.Clamp(Environment.ProcessorCount - 1, 2, 6);
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxWorkers,
            CancellationToken = cancellationToken,
        };

        Parallel.ForEach(write, options, job =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = 0;
            int n = JobUnitCount(job);
            void Step()
            {
                int c = Interlocked.Increment(ref count);
                int d = Interlocked.Increment(ref done);
                onProgress?.Invoke(0.99 * (d - 1) / Math.Max(1, total),
                    job.Kind == PackKind.Score
                        ? $"{job.Name}: mixing … {c}/{n}"
                        : $"{job.Name}: reading … {c}/{n}");
            }

            onProgress?.Invoke(0.99 * Volatile.Read(ref done) / Math.Max(1, total), $"Packing {Path.GetFileName(job.PackPath)}…");
            WritePack(job, rpfPath, ffmpeg, sharedAutomation.Curves, sharedAutomation.Filters, Step, cancellationToken);
            Interlocked.Increment(ref written);
        });

        onProgress?.Invoke(1.0, $"Exported {written} Android pack(s).");
        return written;
    }

    private static int JobUnitCount(PackJob job) => job.Kind switch
    {
        PackKind.Station => AllStationTracks(job.Station!).Count + StationLines(job.Station!).Count,
        PackKind.Podcast => job.Podcast!.Episodes.Count,
        PackKind.Playlist => job.Tracks!.Count,
        PackKind.News => job.Tracks!.Count,
        PackKind.Score => job.Pieces!.Count,
        _ => 0,
    };

    // ------------------------------------------------------------------------------- source collection
    private static List<PackJob> BuildJobs(
        string rpfPath,
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        string? ffmpeg)
    {
        var jobs = new List<PackJob>();
        var byName = new Dictionary<string, PackJob>(StringComparer.Ordinal);
        void Register(PackJob job)
        {
            // Python pack_sources(): a name keys the packs, a later entry replaces an earlier one.
            if (byName.TryGetValue(job.Name, out var earlier)) jobs.Remove(earlier);
            byName[job.Name] = job;
            job.Sig = ComputeSignature(job);
            job.State = !File.Exists(job.PackPath)
                ? "new"
                : AwcPackReader.TryReadSignature(job.PackPath) == job.Sig ? "current" : "changed";
            jobs.Add(job);
        }

        foreach (var st in index.Stations)
        {
            if (AllStationTracks(st).Count == 0 && StationLines(st).Count == 0) continue;
            Register(new PackJob
            {
                Name = st.Name,
                Kind = PackKind.Station,
                Station = st,
                PackPath = Path.Combine(outputDirectory, StationLogoCatalog.Slug(st.Name) + AwcPackFormat.RadioExtension),
            });
        }

        foreach (var pod in index.Podcasts)
        {
            if (pod.Episodes.Count == 0) continue;
            Register(new PackJob
            {
                Name = pod.Name,
                Kind = PackKind.Podcast,
                Podcast = pod,
                PackPath = Path.Combine(outputDirectory, StationLogoCatalog.Slug(pod.Name) + AwcPackFormat.PodcastExtension),
            });
        }

        // Python awc_android._sources: a playlist pack is the stations, podcasts, album and jukeboxes as they stand in the
        // index. The venues and clubs are added to the radio index after the album was built (awc_radio.add_venues), so
        // their songs are part of no playlist — they get a playlist pack of their own here.
        var venues = index.Stations.Where(s => s.IsClubOrMix).ToList();

        var album = index.Album.ToList();
        if (ffmpeg is null)
        {
            // Python: without FFmpeg the album drops the songs it renders (stems / cut).
            album = album.Where(t => t.Stems.Count == 0 && t.Cut.Count == 0).ToList();
        }

        if (album.Count > 0)
        {
            Register(new PackJob
            {
                Name = AlbumName,
                Kind = PackKind.Playlist,
                Tracks = album,
                PackPath = Path.Combine(outputDirectory, StationLogoCatalog.Slug(AlbumName) + AwcPackFormat.PlaylistExtension),
            });
        }

        foreach (var (name, tracks) in index.Jukeboxes)
        {
            if (tracks.Count == 0) continue;
            Register(new PackJob
            {
                Name = name,
                Kind = PackKind.Playlist,
                Tracks = tracks.ToList(),
                PackPath = Path.Combine(outputDirectory, StationLogoCatalog.Slug(name) + AwcPackFormat.PlaylistExtension),
            });
        }

        foreach (var venue in venues)
        {
            var tracks = venue.Songs
                .Where(t => ffmpeg is not null || (t.Stems.Count == 0 && t.Cut.Count == 0))
                .ToList();
            if (tracks.Count == 0) continue;
            Register(new PackJob
            {
                Name = venue.Name,
                Kind = PackKind.Playlist,
                Tracks = tracks,
                PackPath = Path.Combine(outputDirectory, StationLogoCatalog.Slug(venue.Name) + AwcPackFormat.PlaylistExtension),
            });
        }

        if (index.News.Count > 0)
        {
            Register(new PackJob
            {
                Name = NewsName,
                Kind = PackKind.News,
                Tracks = index.News.ToList(),
                PackPath = Path.Combine(outputDirectory, StationLogoCatalog.Slug(NewsName) + AwcPackFormat.NewsExtension),
            });
        }

        if (scoreCache is { Pieces.Count: > 0 })
        {
            foreach (var group in ScoreEngine.Groups)
            {
                var pieces = scoreCache.Pieces
                    .Where(p => p.DurationSeconds >= ScoreMin && GroupKey(p.Group) == group)
                    .ToList();
                if (pieces.Count == 0) continue;
                Register(new PackJob
                {
                    Name = "Score: " + ScoreNames[group],
                    Kind = PackKind.Score,
                    ScoreGroup = group,
                    Pieces = pieces,
                    PackPath = Path.Combine(outputDirectory, "score_" + StationLogoCatalog.Slug(ScoreNames[group]) + AwcPackFormat.ScoreExtension),
                });
            }
        }

        return jobs;
    }

    private static string GroupKey(string group)
    {
        // Python score.json "open_world" -> "openworld" (both spellings exist in the wild).
        string g = group.Replace("_", string.Empty);
        return ScoreEngine.Groups.FirstOrDefault(x => string.Equals(x, g, StringComparison.OrdinalIgnoreCase)) ?? g;
    }

    /// <summary>Python <c>gamedata.tracks_of(st)</c>: songs, jingles, talk, ads, beds (in that order).</summary>
    private static List<RadioTrackEntry> AllStationTracks(RadioStationDefinition st) =>
        [.. st.Songs, .. st.Jingles, .. st.Talk, .. st.Adverts, .. st.MusicBeds];

    /// <summary>Python <c>dj.station_lines(st)</c>: every DJ line once, ordered by <c>[bank position, stream]</c>.</summary>
    private static List<DjSpeechClip> StationLines(RadioStationDefinition st)
    {
        var found = new Dictionary<(long, int), DjSpeechClip>();
        void Take(DjSpeechClip c) => found[(c.BankOffset, c.StreamIndex)] = c;
        foreach (var tr in st.Songs)
        {
            if (tr.DjIntroWindow is not null)
            {
                foreach (var c in tr.DjIntroWindow.Lines) Take(c);
            }

            if (tr.DjOutroWindow is not null)
            {
                foreach (var c in tr.DjOutroWindow.Lines) Take(c);
            }
        }

        foreach (var c in st.DjToAds) Take(c);
        foreach (var c in st.DjToNews) Take(c);
        return found.Keys.OrderBy(k => k.Item1).ThenBy(k => k.Item2).Select(k => found[k]).ToList();
    }

    // ------------------------------------------------------------------------------- signature (Python json.dumps + SHA-1)
    private static string ComputeSignature(PackJob job)
    {
        if (job.Kind == PackKind.Score)
        {
            object what = new List<object?> { Version, ScoreMix, ScoreEntry(job.Name, job.Pieces!, hasLogo: false) };
            return Sha1Hex(PythonJson.Dump(what));
        }

        byte[] logo = job.Kind is PackKind.Station or PackKind.Podcast or PackKind.Playlist
            ? ReadLogo(job.Name)
            : [];
        var entry = job.Kind switch
        {
            PackKind.Station => StationEntry(job.Name, job.Station!, logo.Length > 0),
            PackKind.Podcast => PodcastEntry(job.Name, job.Podcast!, logo.Length > 0),
            PackKind.Playlist => PlaylistEntry(job.Name, job.Tracks!, logo.Length > 0),
            _ => NewsEntry(job.Name, job.Tracks!),
        };
        var sources = new List<object?>();
        foreach (var (baseOff, idx, length) in SourceStreams(job))
        {
            sources.Add(new List<object?> { length, baseOff, idx });
        }

        string dump = PythonJson.Dump(new List<object?> { Version, RadioAudio, entry, sources });
        using var sha = SHA1.Create();
        sha.TransformBlock(Encoding.UTF8.GetBytes(dump), 0, Encoding.UTF8.GetByteCount(dump), null, 0);
        if (logo.Length > 0)
        {
            sha.TransformBlock(logo, 0, logo.Length, null, 0);
        }

        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexStringLower(sha.Hash!).ToLowerInvariant();
    }

    /// <summary>
    /// Python <c>signature()</c> sources: <c>[[item length, base, idx] …]</c> for every stream the pack
    /// holds — each track's parts (or its own stream), then the station's DJ lines.
    /// </summary>
    private static IEnumerable<(long Base, int Idx, long? Length)> SourceStreams(PackJob job)
    {
        IEnumerable<RadioTrackEntry> tracks = job.Kind switch
        {
            PackKind.Station => AllStationTracks(job.Station!),
            PackKind.Podcast => job.Podcast!.Episodes,
            _ => job.Tracks!,
        };
        foreach (var tr in tracks)
        {
            foreach (var s in TrackStreams(tr)) yield return s;
        }

        if (job.Kind == PackKind.Station)
        {
            foreach (var line in StationLines(job.Station!))
            {
                yield return (line.BankOffset, line.StreamIndex, line.ItemLength > 0 ? line.ItemLength : null);
            }
        }
    }

    private static IEnumerable<(long Base, int Idx, long? Length)> TrackStreams(RadioTrackEntry tr)
    {
        if (tr.Parts.Count > 0)
        {
            foreach (var p in tr.Parts)
            {
                yield return (p.BaseOffset, p.StreamIndex, p.Length > 0 ? p.Length : null);
            }

            yield break;
        }

        yield return (tr.BaseOffset, tr.StreamIndex, tr.Length > 0 ? tr.Length : null);
    }

    private static string Sha1Hex(string text)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash).ToLowerInvariant();
    }

    private static byte[] ReadLogo(string name)
    {
        if (string.Equals(name, AlbumName, StringComparison.Ordinal))
        {
            string albumCover = StationLogoCatalog.ResolveIconPath(name);
            return !string.IsNullOrEmpty(albumCover) && File.Exists(albumCover) ? File.ReadAllBytes(albumCover) : [];
        }

        string p = StationLogoCatalog.ResolveIconPath(name);
        return !string.IsNullOrEmpty(p) && File.Exists(p) ? File.ReadAllBytes(p) : [];
    }

    // ------------------------------------------------------------------------------- manifest entries (station_entry port)
    private static Dictionary<string, object?> NewsEntry(string name, List<RadioTrackEntry> items) => new()
    {
        ["name"] = name,
        ["items"] = PlainTracks(items, titles: false),
    };

    private static Dictionary<string, object?> ScoreEntry(string name, List<ScorePiece> pieces, bool hasLogo)
    {
        var piecesOut = new List<object?>();
        foreach (var x in pieces)
        {
            var rec = new Dictionary<string, object?>
            {
                ["k"] = "s_" + x.Id,
                ["g"] = x.Subgroup,
                ["t"] = x.Title,
                ["s"] = x.DurationSeconds,
            };
            if (!string.IsNullOrEmpty(x.Name)) rec["n"] = x.Name;
            if (x.Bpm != 0) rec["bpm"] = x.Bpm;
            if (x.Parts.Count > 1)
            {
                var marks = new List<object?>();
                double tAcc = 0.0;
                for (int idxP = 0; idxP < x.Parts.Count; idxP++)
                {
                    marks.Add(new List<object?> { Math.Round(tAcc, 2), $"Part {idxP + 1}" });
                    tAcc += x.Parts[idxP].DurationSeconds;
                }

                rec["p"] = marks;
            }

            piecesOut.Add(rec);
        }

        string groupName = pieces.Count > 0 ? GroupKey(pieces[0].Group) : "openworld";
        return new Dictionary<string, object?>
        {
            ["name"] = ScoreNames.TryGetValue(groupName, out string? gname) ? gname : groupName,
            ["group"] = groupName,
            ["logo"] = "",
            ["pieces"] = piecesOut,
        };
    }

    private static Dictionary<string, object?> PlaylistEntry(string name, List<RadioTrackEntry> songs, bool hasLogo) => new()
    {
        ["name"] = name,
        ["logo"] = hasLogo ? $"logos/{StationLogoCatalog.Slug(name)}.png" : "",
        ["songs"] = SongTracks(songs),
    };

    private static Dictionary<string, object?> PodcastEntry(string name, PodcastDefinition pod, bool hasLogo)
    {
        var episodes = new List<object?>();
        foreach (var e in pod.Episodes)
        {
            var rec = new Dictionary<string, object?>
            {
                ["k"] = TrackKey(e),
                ["s"] = e.DurationSeconds,
            };
            // Python: {"t": e["name"]} — the episode name, not the title.
            string epName = !string.IsNullOrEmpty(e.EpisodeName) ? e.EpisodeName : e.Title;
            if (!string.IsNullOrEmpty(epName)) rec["t"] = epName;
            episodes.Add(rec);
        }

        return new Dictionary<string, object?>
        {
            ["name"] = name,
            ["logo"] = hasLogo ? $"logos/{StationLogoCatalog.Slug(name)}.png" : "",
            ["episodes"] = episodes,
        };
    }

    private static Dictionary<string, object?> StationEntry(string name, RadioStationDefinition st, bool hasLogo)
    {
        var entry = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["logo"] = hasLogo ? $"logos/{StationLogoCatalog.Slug(name)}.png" : "",
            ["songs"] = SongTracks(st.Songs),
            ["jingles"] = PlainTracks(st.Jingles, titles: false),
        };
        if (st.Adverts.Count > 0)
        {
            entry["ads"] = st.Adverts
                .Select<RadioTrackEntry, object?>(a => new Dictionary<string, object?>
                {
                    ["k"] = TrackKey(a),
                    ["t"] = a.Title,
                    ["s"] = a.DurationSeconds,
                })
                .ToList();
        }

        if (st.Talk.Count > 0) entry["talk"] = PlainTracks(st.Talk, titles: true);
        if (st.HasNews) entry["news"] = true;
        if (st.MusicBeds.Count > 0) entry["beds"] = PlainTracks(st.MusicBeds, titles: false);
        if (st.Rules is not null) entry["rules"] = RulesEntry(st.Rules);

        var lines = StationLines(st);
        if (lines.Count > 0)
        {
            entry["voices"] = lines
                .Select<DjSpeechClip, object?>(x => new Dictionary<string, object?>
                {
                    ["k"] = TrackKey(x),
                    ["s"] = x.DurationSeconds,
                })
                .ToList();
            var songRecs = (List<object?>)entry["songs"]!;
            for (int i = 0; i < st.Songs.Count && i < songRecs.Count; i++)
            {
                var own = st.Songs[i];
                if (own.DjIntroWindow is null && own.DjOutroWindow is null) continue;
                var dj = new Dictionary<string, object?>();
                foreach (var (key, win) in new[] { ("i", own.DjIntroWindow), ("o", own.DjOutroWindow) })
                {
                    if (win is null) continue;
                    dj[key] = new List<object?>
                    {
                        win.StartSeconds,
                        win.EndSeconds,
                        win.Lines.Select(x => (object?)LineKey(x)).ToList(),
                    };
                }

                if (dj.Count > 0 && songRecs[i] is Dictionary<string, object?> songRec)
                {
                    songRec["dj"] = dj;
                }
            }

            if (st.DjToAds.Count > 0) entry["toads"] = st.DjToAds.Select(x => (object?)LineKey(x)).ToList();
            if (st.DjToNews.Count > 0) entry["tonews"] = st.DjToNews.Select(x => (object?)LineKey(x)).ToList();
        }

        if (st.Rules?.IsTalkRadio == true || st.Songs.Any(s => s.Parts.Count > 0 && !s.IsDjSet))
        {
            entry["kind"] = "talk";
        }

        return entry;
    }

    /// <summary>Python <c>key</c> for a DJ line entry: <c>"%s_%s" % (bank, stream)</c>.</summary>
    private static string LineKey(DjSpeechClip x) => $"{x.BankOffset}_{x.StreamIndex}";

    // ------------------------------------------------------------------------------- track lists (_songs / _plain / track_key)
    /// <summary>Python <c>track_key</c>: the programme of the Android app hashes it.</summary>
    private static string TrackKey(RadioTrackEntry tr)
    {
        if (tr.Cut.Count >= 2) return $"{tr.BaseOffset}_{tr.StreamIndex}c{(int)tr.Cut[0]}";
        if (tr.Stems.Count > 0) return $"{tr.BaseOffset}_{tr.StreamIndex}s{tr.Stems.Count}";
        return $"{tr.BaseOffset}_{tr.StreamIndex}" + (tr.Parts.Count > 0 ? $"x{tr.Parts.Count}" : "");
    }

    private static string TrackKey(DjSpeechClip x) => $"{x.BankOffset}_{x.StreamIndex}";

    private static List<object?> SongTracks(IReadOnlyList<RadioTrackEntry> tracks)
    {
        var outList = new List<object?>();
        foreach (var s in tracks)
        {
            var rec = new Dictionary<string, object?>
            {
                ["k"] = TrackKey(s),
                ["t"] = s.Title,
                ["a"] = s.Artist,
                ["s"] = s.DurationSeconds,
            };
            if (s.Chapters.Count > 0)
            {
                rec["m"] = s.Chapters
                    .Select(c => (object?)new List<object?> { c.StartSeconds, c.Title, c.Artist })
                    .ToList();
            }

            if (s.CueInSeconds != 0) rec["c"] = s.CueInSeconds;
            outList.Add(rec);
        }

        return outList;
    }

    private static List<object?> PlainTracks(IReadOnlyList<RadioTrackEntry> tracks, bool titles)
    {
        var outList = new List<object?>();
        foreach (var x in tracks)
        {
            var rec = new Dictionary<string, object?>
            {
                ["k"] = TrackKey(x),
                ["s"] = x.DurationSeconds,
            };
            if (titles)
            {
                if (!string.IsNullOrEmpty(x.Title)) rec["t"] = x.Title;
                if (!string.IsNullOrEmpty(x.Artist)) rec["a"] = x.Artist;
            }

            if (x.NeedsMusicBed) rec["b"] = 1;
            outList.Add(rec);
        }

        return outList;
    }

    // ------------------------------------------------------------------------------- rules (the whole Python rules dict)
    private static Dictionary<string, object?> RulesEntry(StationProgrammeRules rules)
    {
        var table = new Dictionary<string, object?>();
        foreach (var (after, rows) in rules.Table)
        {
            table[after] = rows
                .Select<RuleRow, object?>(row => new List<object?>
                {
                    row.FollowerCategory,
                    row.Factors.Select(FactorValue).ToList(),
                })
                .ToList();
        }

        var mix = new Dictionary<string, object?>();
        foreach (var (before, byAfter) in rules.Transitions)
        {
            var own = new Dictionary<string, object?>();
            foreach (var (after, rows) in byAfter)
            {
                own[after] = rows
                    .Select<TransitionRule, object?>(r => new List<object?>
                    {
                        r.Weight, r.MoveMs, r.OutFadeMs, r.OutShape, r.StartOffsetMs, r.InFadeMs, r.InShape,
                    })
                    .ToList();
            }

            mix[before] = own;
        }

        var entry = new Dictionary<string, object?>
        {
            ["table"] = table,
            ["history"] = new Dictionary<string, object?>(rules.History.ToDictionary(kv => kv.Key, kv => (object?)kv.Value)),
            ["sequence"] = rules.Sequence,
            ["mix"] = mix,
            ["pools"] = new Dictionary<string, object?>(rules.Pools.ToDictionary(kv => kv.Key, kv => (object?)kv.Value.ToList())),
        };
        if (rules.AdvertKeys.Count > 0) entry["ads"] = rules.AdvertKeys;
        if (rules.IsTalkRadio) entry["talkradio"] = true;
        return entry;
    }

    private static object? FactorValue(RuleFactor f)
    {
        if (f.Kind == "const") return f.ConstantValue;
        var curve = new List<object?>();
        if (f.Curve?.Points is { Count: > 0 })
        {
            foreach (var pt in f.Curve.Points)
            {
                curve.Add(new List<object?> { pt[0], pt[1] });
            }
        }
        else if (f.Curve?.Table is { Count: > 0 })
        {
            curve.AddRange(f.Curve.Table.Select(v => (object?)v));
        }

        return new List<object?> { f.Kind, f.Category, curve };
    }

    // ------------------------------------------------------------------------------- writing a pack
    private static void WritePack(
        PackJob job,
        string rpfPath,
        string? ffmpeg,
        Dictionary<uint, List<ScoreGainCurve>>? clipCurves,
        Dictionary<uint, List<ScoreFilterMod>>? clipFilters,
        Action step,
        CancellationToken ct)
    {
        string work = Path.Combine(
            Path.GetDirectoryName(job.PackPath)!,
            ".awc_pack_work_" + Path.GetFileNameWithoutExtension(job.PackPath));
        string partPath = job.PackPath + ".part";
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            Directory.CreateDirectory(work);

            using (var writer = new AwcPackWriter(partPath))
            {
                Dictionary<string, object?> entry;
                byte[] logo = job.Kind is PackKind.Station or PackKind.Podcast or PackKind.Playlist ? ReadLogo(job.Name) : [];
                if (job.Kind == PackKind.Score)
                {
                    var (lengths, mixes) = WriteScorePack(writer, job.Pieces!, rpfPath, work, clipCurves, clipFilters, step, ct);
                    entry = ScoreEntry(job.Name, job.Pieces!, hasLogo: false);
                    var outPieces = new List<object?>();
                    var pieces = (List<object?>)entry["pieces"]!;
                    for (int i = 0; i < pieces.Count; i++)
                    {
                        var rec = (Dictionary<string, object?>)pieces[i]!;
                        string key = (string)rec["k"]!;
                        if (!lengths.TryGetValue(key, out double sec)) continue;
                        rec["s"] = sec;
                        if (mixes.TryGetValue(key, out var recipe)) rec["mix"] = recipe;
                        outPieces.Add(rec);
                    }

                    entry["pieces"] = outPieces;
                }
                else
                {
                    entry = job.Kind switch
                    {
                        PackKind.Station => TrackPackEntry(writer, job.Name, job.Station!, rpfPath, work, ffmpeg, step, ct),
                        PackKind.Podcast => PodcastPackEntry(writer, job.Name, job.Podcast!, rpfPath, work, ffmpeg, step, ct),
                        PackKind.Playlist => PlaylistPackEntry(writer, job.Name, job.Tracks!, rpfPath, work, ffmpeg, step, ct),
                        _ => NewsPackEntry(writer, job.Name, job.Tracks!, rpfPath, work, ffmpeg, step, ct),
                    };
                }

                if (logo.Length > 0)
                {
                    string logoKey = $"logos/{StationLogoCatalog.Slug(job.Name)}.png";
                    writer.AddEntry(logoKey, logo);
                }

                // Python export_packs(): meta key order v / created / sig / stations / <kind>…
                var meta = new Dictionary<string, object?>
                {
                    ["v"] = Version,
                    ["created"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                    ["sig"] = job.Sig,
                    ["stations"] = job.Kind == PackKind.Station ? new List<object?> { entry } : new List<object?>(),
                };
                switch (job.Kind)
                {
                    case PackKind.Podcast:
                        meta["podcasts"] = new List<object?> { entry };
                        break;
                    case PackKind.Playlist:
                        meta["playlists"] = new List<object?> { entry };
                        break;
                    case PackKind.News:
                        meta["news"] = new List<object?> { entry };
                        break;
                    case PackKind.Score:
                        meta["scores"] = new List<object?> { entry };
                        break;
                }

                writer.Finish(meta);
            }

            File.Move(partPath, job.PackPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { /* best effort */ }
            throw;
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }
    }

    private static Dictionary<string, object?> TrackPackEntry(
        AwcPackWriter writer, string name, RadioStationDefinition st, string rpfPath, string work,
        string? ffmpeg, Action step, CancellationToken ct)
    {
        // Python _write_tracks(): one file per track_key — a key that appears twice is written once.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tr in AllStationTracks(st))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(TrackKey(tr))) continue;
            AddTrackFile(writer, rpfPath, tr, work, ffmpeg, step, ct);
        }

        foreach (var line in StationLines(st))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(TrackKey(line))) continue;
            AddLineFile(writer, rpfPath, line, work, ffmpeg, step);
        }

        return StationEntry(name, st, ReadLogo(name).Length > 0);
    }

    private static Dictionary<string, object?> PodcastPackEntry(
        AwcPackWriter writer, string name, PodcastDefinition pod, string rpfPath, string work,
        string? ffmpeg, Action step, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ep in pod.Episodes)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(TrackKey(ep))) continue;
            AddTrackFile(writer, rpfPath, ep, work, ffmpeg, step, ct);
        }

        return PodcastEntry(name, pod, ReadLogo(name).Length > 0);
    }

    private static Dictionary<string, object?> PlaylistPackEntry(
        AwcPackWriter writer, string name, List<RadioTrackEntry> tracks, string rpfPath, string work,
        string? ffmpeg, Action step, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tr in tracks)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(TrackKey(tr))) continue;
            AddTrackFile(writer, rpfPath, tr, work, ffmpeg, step, ct);
        }

        return PlaylistEntry(name, tracks, ReadLogo(name).Length > 0);
    }

    private static Dictionary<string, object?> NewsPackEntry(
        AwcPackWriter writer, string name, List<RadioTrackEntry> items, string rpfPath, string work,
        string? ffmpeg, Action step, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tr in items)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(TrackKey(tr))) continue;
            AddTrackFile(writer, rpfPath, tr, work, ffmpeg, step, ct);
        }

        return NewsEntry(name, items);
    }

    /// <summary>
    /// Python <c>_write_tracks</c>: extract one track out of the archive and add it as <c>t/<key></c>,
    /// re-wrapped into a clean Ogg file (<c>_remux</c>) when FFmpeg is there.
    /// </summary>
    private static void AddTrackFile(
        AwcPackWriter writer, string rpfPath, RadioTrackEntry tr, string work,
        string? ffmpeg, Action step, CancellationToken ct)
    {
        string key = TrackKey(tr);
        if (string.IsNullOrWhiteSpace(rpfPath) || !File.Exists(rpfPath))
        {
            // No archive configured: the pack still gets its manifest entry (parity test).
            step();
            return;
        }

        string orig = Path.Combine(work, key + ".orig");
        ExtractTrack(rpfPath, tr, orig, work, ffmpeg, ct);
        step();
        string clean = Path.Combine(work, key + ".out");
        Remux(ffmpeg, orig, clean);
        writer.AddFile("t/" + key, clean);
    }

    /// <summary>Python <c>awc_dj.line_track</c> as a file: one line of a speech container.</summary>
    private static void AddLineFile(
        AwcPackWriter writer, string rpfPath, DjSpeechClip line, string work,
        string? ffmpeg, Action step)
    {
        string key = TrackKey(line);
        if (string.IsNullOrWhiteSpace(rpfPath) || !File.Exists(rpfPath))
        {
            // No archive configured: the pack still gets its manifest entry (parity test).
            step();
            return;
        }

        string orig = Path.Combine(work, key + ".orig");
        var speech = new SpeechFile(rpfPath, line.BankOffset, line.ItemLength > 0 ? line.ItemLength : null);
        if (line.StreamIndex < 0 || line.StreamIndex >= speech.Streams.Count)
        {
            throw new InvalidDataException($"Speech stream {line.StreamIndex} missing at {line.BankOffset}.");
        }

        short hr = speech.Streams[line.StreamIndex].Headroom;
        var w = new OggOpusWriter(orig, 0x4157u + (uint)line.StreamIndex, Rate,
            outputGain: OggOpusWriter.HeadroomToOpusGain(hr));
        try
        {
            speech.Feed(new Dictionary<int, OggOpusWriter> { [line.StreamIndex] = w });
        }
        finally
        {
            w.Dispose();
        }

        step();
        string clean = Path.Combine(work, key + ".out");
        Remux(ffmpeg, orig, clean);
        writer.AddFile("t/" + key, clean);
    }

    /// <summary>
    /// Python <c>awc_radio.extract_track</c>: a talk show's parts joined end to end, a multi-layer
    /// recording or cut-out mix rendered with FFmpeg, else one stream 1:1.
    /// </summary>
    private static void ExtractTrack(
        string rpfPath, RadioTrackEntry tr, string dst, string work, string? ffmpeg, CancellationToken ct)
    {
        if (tr.Stems.Count > 0 || tr.Cut.Count >= 2)
        {
            RenderTrack(rpfPath, tr, dst, work, ffmpeg, ct);
            return;
        }

        if (tr.Parts.Count > 0)
        {
            var parts = new List<(AwcFile Awc, int StreamIndex)>();
            foreach (var p in tr.Parts)
            {
                parts.Add((new AwcFile(rpfPath, p.BaseOffset, p.Length > 0 ? p.Length : null), p.StreamIndex));
            }

            AwcFile.JoinStreams(parts, dst, ct);
            return;
        }

        // Python awc_android RADIO_AUDIO 2: the AWC headroom goes into the OpusHead output gain, so the app plays
        // a stream at the loudness the game mixes it to (the default, spelled out here because the signature depends on it).
        var awc = new AwcFile(rpfPath, tr.BaseOffset, tr.Length > 0 ? tr.Length : null);
        awc.Extract(new Dictionary<int, string> { [tr.StreamIndex] = dst }, applyHeadroom: true, cancellationToken: ct);
    }

    /// <summary>
    /// Python <c>awc_radio._render</c>: the layers <c>stems</c> added up, or the seconds <c>cut</c> of a
    /// mix — FFmpeg <c>amix=…:normalize=0,alimiter=limit=0.89</c>, libopus 192 kbit/s.
    /// </summary>
    private static void RenderTrack(
        string rpfPath, RadioTrackEntry tr, string dst, string work, string? ffmpeg, CancellationToken ct)
    {
        if (ffmpeg is null)
        {
            throw new InvalidOperationException("FFmpeg is needed to render multi-layer and cut recordings.");
        }

        var wanted = tr.Stems.Count > 0 ? tr.Stems : new List<int> { tr.StreamIndex };
        var inputs = new List<string>();
        try
        {
            foreach (int idx in wanted)
            {
                string partOut = Path.Combine(work, $"{tr.BaseOffset}_{idx}.opus");
                var awc = new AwcFile(rpfPath, tr.BaseOffset, tr.Length > 0 ? tr.Length : null);
                awc.Extract(new Dictionary<int, string> { [idx] = partOut }, cancellationToken: ct);
                inputs.Add(partOut);
            }

            var args = new List<string> { "-v", "error", "-y" };
            if (tr.Cut.Count >= 2)
            {
                args.Add("-ss");
                args.Add(FormattableString.Invariant($"{tr.Cut[0]:0.00}"));
                args.Add("-t");
                args.Add(FormattableString.Invariant($"{tr.Cut[1] - tr.Cut[0]:0.00}"));
            }

            foreach (string input in inputs)
            {
                args.Add("-i");
                args.Add(input);
            }

            if (inputs.Count > 1)
            {
                args.Add("-filter_complex");
                args.Add($"amix=inputs={inputs.Count}:duration=longest:normalize=0,alimiter=limit=0.89:level=disabled");
            }

            args.AddRange(["-c:a", "libopus", "-b:a", "192k", "-f", "ogg", dst]);
            RunFfmpeg(ffmpeg, args, ct);
        }
        finally
        {
            foreach (string path in inputs)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>Python <c>_remux</c>: re-wrap the Opus packets into a clean Ogg file; falls back to a plain copy.</summary>
    private static void Remux(string? ffmpeg, string src, string dst)
    {
        if (ffmpeg is not null)
        {
            var args = new List<string> { "-v", "error", "-y", "-threads", "1", "-i", src, "-vn", "-map_metadata", "-1", "-c:a", "copy", "-f", "ogg", dst };
            try
            {
                RunFfmpeg(ffmpeg, args, CancellationToken.None);
                if (File.Exists(dst) && new FileInfo(dst).Length > 0)
                {
                    return;
                }
            }
            catch (Exception)
            {
                // fall back to a plain copy
            }
        }

        File.Copy(src, dst, overwrite: true);
    }

    private static void RunFfmpeg(string ffmpeg, List<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            proc.WaitForExitAsync(ct).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }

        string stderr = stderrTask.Result;
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg: {stderr[^Math.Min(300, stderr.Length)..]}");
        }
    }

    // ------------------------------------------------------------------------------- score packs (_write_score)
    /// <summary>
    /// Python <c>_write_score</c>: copy/menu/places pieces as finished Ogg Opus tracks (<c>t/s_<id></c>),
    /// interactive pieces as deduplicated raw Opus stems (<c>s/<pos_hex></c>) plus timeline recipes for
    /// on-device mixing in <c>ScoreMixPlayer</c>. FFmpeg is only needed for multi-layer copies.
    /// </summary>
    private static (Dictionary<string, double> Lengths, Dictionary<string, List<object?>> Mixes) WriteScorePack(
        AwcPackWriter writer,
        List<ScorePiece> pieces,
        string rpfPath,
        string work,
        Dictionary<uint, List<ScoreGainCurve>>? clipCurves,
        Dictionary<uint, List<ScoreFilterMod>>? clipFilters,
        Action step,
        CancellationToken ct)
    {
        var lengths = new Dictionary<string, double>();
        var mixes = new Dictionary<string, List<object?>>();
        var copyPieces = pieces.Where(p => p.IsDirectCopy).ToList();
        var mixPieces = pieces.Where(p => !p.IsDirectCopy).ToList();

        foreach (var piece in copyPieces)
        {
            ct.ThrowIfCancellationRequested();
            string key = "s_" + piece.Id;
            string dst = Path.Combine(work, key + ".opus");
            double seconds = RenderCopyPiece(rpfPath, piece, dst, work, ct);
            step();
            if (seconds >= ScoreMin)
            {
                writer.AddFile("t/" + key, dst);
                lengths[key] = Math.Round(seconds, 2);
            }
        }

        if (mixPieces.Count > 0)
        {
            var uniqueStems = new Dictionary<long, (long Size, long Frames)>();
            var recipes = new List<(string Key, double Sec, List<object?> Clips)>();
            foreach (var piece in mixPieces)
            {
                ct.ThrowIfCancellationRequested();
                var (placed, total) = ScoreEngine.BuildTimeline(piece.Parts);
                if (placed.Count == 0 || total < ScoreMin)
                {
                    step();
                    continue;
                }

                var clips = new List<object?>();
                long maxEnd = 0;
                foreach (var pl in placed.OrderBy(p => p.BeginSeconds))
                {
                    ScoreClip c = pl.Clip;
                    long pos = c.Pos;
                    long size = c.Size;
                    long stemFrames = c.Frames;
                    if (size <= 0 || stemFrames <= 0) continue;
                    uniqueStems.TryGetValue(pos, out var known);
                    uniqueStems[pos] = (size, Math.Max(known.Frames, stemFrames));
                    long startF = (long)Math.Round(pl.BeginSeconds * Rate);
                    long durF = (long)Math.Round(pl.LengthSeconds * Rate);
                    if (durF <= 0) continue;
                    int isLoop = c.IsLoop ? 1 : 0;
                    short hr = c.Headroom;
                    // The clip's own AWC headroom (centibels) and the stem's mix level from the music chunk.
                    double gain = Math.Round(Math.Pow(10.0, -hr / 2000.0) * Math.Max(0.0001, c.StemGain), 5);
                    long fadeInF = (long)Math.Round(c.FadeInMs * (double)Rate / 1000.0);
                    string stemName = c.StemName ?? string.Empty;
                    clips.Add(BuildScoreClipEntry(pos, startF, durF, isLoop, gain, fadeInF, stemFrames, stemName,
                        c.ClipHash, clipCurves, clipFilters, xfadeInFrames: 0, xfadeOutFrames: 0));
                    long endF = startF + (isLoop == 1 ? durF : Math.Min(durF, stemFrames));
                    if (endF > maxEnd) maxEnd = endF;
                }

                if (clips.Count > 0 && maxEnd > 0)
                {
                    double sec = Math.Round(maxEnd / (double)Rate, 2);
                    if (sec >= ScoreMin)
                    {
                        recipes.Add(("s_" + piece.Id, sec, clips));
                    }
                }

                step();
            }

            // Extract each unique raw Opus stem once (headroom 0: the gain is applied by ScoreMixPlayer).
            // The budget cuts each stem at its declared frame count, so the pack's stems end where
            // the recipes expect them to instead of running into duplicated boundary packets.
            string stemTmp = Path.Combine(work, "_stem.opus");
            foreach (var (pos, stem) in uniqueStems.OrderBy(kv => kv.Key))
            {
                ct.ThrowIfCancellationRequested();
                var source = new RawBankOpusPacketSource(rpfPath, pos, stem.Size, frameBudget: stem.Frames);
                source.WriteOggOpus(stemTmp);
                writer.AddFile("s/" + pos.ToString("x"), stemTmp);
            }

            foreach (var (key, sec, clips) in recipes)
            {
                lengths[key] = sec;
                mixes[key] = clips;
            }
        }

        return (lengths, mixes);
    }

    /// <summary>
    /// Writes one extra score pack holding the mission branch mixes: a synthetic
    /// <c>branches</c> score group whose pieces are ScoreMix recipes over the raw bank stems of
    /// the referenced pieces, so the Android app mixes them on device with the same
    /// <c>ScoreMixPlayer</c> as the interactive pieces. Tokens reference pieces by id, internal
    /// name or title; <c>MissionMixEngine.SilenceToken</c> inserts a 2-second BPM-transition pause.
    /// Pieces without interactive parts are skipped (their recordings live in their group packs).
    /// </summary>
    public static int ExportBranchMixes(
        string rpfPath,
        IReadOnlyList<(string Label, IReadOnlyList<string> Tokens)> branches,
        IReadOnlyList<ScorePiece> pieces,
        string outputDirectory,
        Action<double, string>? progress = null,
        CancellationToken ct = default)
    {
        if (branches.Count == 0) return 0;

        var byId = new Dictionary<string, ScorePiece>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, ScorePiece>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in pieces)
        {
            if (!string.IsNullOrWhiteSpace(p.Id)) byId.TryAdd(p.Id, p);
            if (!string.IsNullOrWhiteSpace(p.Name)) byName.TryAdd(p.Name, p);
            if (!string.IsNullOrWhiteSpace(p.Title)) byName.TryAdd(p.Title, p);
        }

        var recipes = new List<(string Key, string Label, double Sec, List<object?> Clips)>();
        var (clipCurves, clipFilters) = LoadScoreAutomation(rpfPath);
        var uniqueStems = new Dictionary<long, (long Size, long Frames)>();
        int index = 0;
        foreach (var (label, tokens) in branches)
        {
            ct.ThrowIfCancellationRequested();
            // Resolve sequence first so Auto crossfade overlaps (1-bar beat-synced within ±2 BPM, else 1.5 s)
            // can be computed between consecutive non-silence pieces.
            var resolved = new List<ScorePiece?>();
            foreach (string token in tokens)
            {
                if (token == MissionMixEngine.SilenceToken)
                {
                    resolved.Add(null);
                    continue;
                }

                if (!byId.TryGetValue(token, out var piece) && !byName.TryGetValue(token, out piece)) continue;
                if (piece.IsDirectCopy || piece.Parts.Count == 0) continue;
                resolved.Add(piece);
            }

            var overlapAfter = new double[resolved.Count];
            for (int i = 0; i + 1 < resolved.Count; i++)
            {
                var prev = resolved[i];
                var next = resolved[i + 1];
                if (prev is null || next is null) continue;
                double secs = 1.5;
                if (prev.Bpm >= 20.0 && next.Bpm >= 20.0 && Math.Abs(prev.Bpm - next.Bpm) <= 2.0)
                {
                    double avgBpm = 0.5 * (prev.Bpm + next.Bpm);
                    int bpb = prev.Parts[0].BeatsPerBar is >= 1 and <= 16 ? prev.Parts[0].BeatsPerBar : 4;
                    secs = Math.Clamp(bpb * (60.0 / avgBpm), 0.5, 4.0);
                }

                double maxAllowed = Math.Min(prev.DurationSeconds, next.DurationSeconds) * 0.45;
                overlapAfter[i] = Math.Max(0.0, Math.Min(secs, maxAllowed));
            }

            var clips = new List<object?>();
            double offset = 0.0;
            double maxEndSec = 0.0;
            for (int i = 0; i < resolved.Count; i++)
            {
                var piece = resolved[i];
                if (piece is null)
                {
                    offset += 2.0; // explicit silence pause
                    continue;
                }

                long xfadeInFrames = i > 0 && overlapAfter[i - 1] > 0.0
                    ? (long)Math.Round(overlapAfter[i - 1] * Rate)
                    : 0;
                long xfadeOutFrames = overlapAfter[i] > 0.0
                    ? (long)Math.Round(overlapAfter[i] * Rate)
                    : 0;

                var (placed, _) = ScoreEngine.BuildTimeline(piece.Parts);
                foreach (var pl in placed.OrderBy(p => p.BeginSeconds))
                {
                    ScoreClip c = pl.Clip;
                    long pos = c.Pos;
                    long size = c.Size;
                    long stemFrames = c.Frames;
                    if (size <= 0 || stemFrames <= 0) continue;
                    uniqueStems.TryGetValue(pos, out var known);
                    uniqueStems[pos] = (size, Math.Max(known.Frames, stemFrames));
                    long startF = (long)Math.Round((offset + pl.BeginSeconds) * Rate);
                    long durF = (long)Math.Round(pl.LengthSeconds * Rate);
                    if (durF <= 0) continue;
                    short hr = c.Headroom;
                    // The clip's own AWC headroom (centibels) and the stem's mix level from the music chunk.
                    double gain = Math.Round(Math.Pow(10.0, -hr / 2000.0) * Math.Max(0.0001, c.StemGain), 5);
                    long fadeInF = (long)Math.Round(c.FadeInMs * (double)Rate / 1000.0);
                    clips.Add(BuildScoreClipEntry(pos, startF, durF, c.IsLoop ? 1 : 0, gain, fadeInF, stemFrames,
                        c.StemName ?? string.Empty, c.ClipHash, clipCurves, clipFilters, xfadeInFrames, xfadeOutFrames));
                }

                double pieceEnd = offset + piece.DurationSeconds;
                if (pieceEnd > maxEndSec) maxEndSec = pieceEnd;
                offset = pieceEnd - overlapAfter[i];
            }

            if (clips.Count == 0 || maxEndSec <= 0) continue;
            recipes.Add(("b_" + index, string.IsNullOrWhiteSpace(label) ? $"Branch {index + 1}" : label,
                Math.Round(maxEndSec, 2), clips));
            index++;
        }

        if (recipes.Count == 0) return 0;

        Directory.CreateDirectory(outputDirectory);
        string packPath = Path.Combine(outputDirectory, "branch_mixes" + AwcPackFormat.ScoreExtension);
        string work = Path.Combine(outputDirectory, ".awc_pack_work");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        try
        {
            using (var writer = new AwcPackWriter(packPath))
            {
                string stemTmp = Path.Combine(work, "_stem.opus");
                foreach (var (pos, stem) in uniqueStems.OrderBy(kv => kv.Key))
                {
                    ct.ThrowIfCancellationRequested();
                    var source = new RawBankOpusPacketSource(rpfPath, pos, stem.Size, frameBudget: stem.Frames);
                    source.WriteOggOpus(stemTmp);
                    writer.AddFile("s/" + pos.ToString("x"), stemTmp);
                }

                var piecesOut = new List<object?>();
                foreach (var (key, label, sec, clips) in recipes)
                {
                    piecesOut.Add(new Dictionary<string, object?>
                    {
                        ["k"] = key,
                        ["t"] = label,
                        ["s"] = sec,
                        ["mix"] = clips,
                    });
                }

                writer.Finish(new Dictionary<string, object?>
                {
                    ["name"] = "Branch mixes",
                    ["group"] = "branches",
                    ["logo"] = "",
                    ["pieces"] = piecesOut,
                });
            }

            progress?.Invoke(1.0, $"Branch mixes: {recipes.Count} recipe(s).");
            return 1;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Python <c>awc_score._copy</c>: a finished recording as it is in the archive; one in several layers
    /// is added up with FFmpeg. Returns the piece's own length (Python behaviour).
    /// </summary>
    private static double RenderCopyPiece(string rpfPath, ScorePiece piece, string dst, string work, CancellationToken ct)
    {
        var layers = piece.Stems.OrderBy(s => s.Number ?? 0).ToList();
        var tags = new Dictionary<string, string>
        {
            ["TITLE"] = piece.Title,
            ["ALBUM"] = piece.Subgroup,
        };
        if (layers.Count == 1)
        {
            var st = layers[0];
            var awc = new AwcFile(rpfPath, st.BaseOffset, st.Length > 0 ? st.Length : null);
            awc.Extract(
                new Dictionary<int, string> { [st.StreamIndex] = dst },
                cancellationToken: ct,
                tags: new Dictionary<int, IReadOnlyDictionary<string, string>> { [st.StreamIndex] = tags });
            return piece.DurationSeconds;
        }

        if (layers.Count == 0)
        {
            return 0;
        }

        string? ffmpeg = FfmpegLocator.FindFfmpeg();
        if (ffmpeg is null)
        {
            throw new InvalidOperationException("FFmpeg is needed to mix or convert the score.");
        }

        var inputs = new List<string>();
        try
        {
            foreach (var st in layers)
            {
                string partOut = Path.Combine(work, $"plain{st.StreamIndex}.opus");
                var awc = new AwcFile(rpfPath, st.BaseOffset, st.Length > 0 ? st.Length : null);
                awc.Extract(new Dictionary<int, string> { [st.StreamIndex] = partOut }, cancellationToken: ct);
                inputs.Add(partOut);
            }

            var args = new List<string> { "-v", "info", "-hide_banner", "-nostats", "-y", "-threads", "1" };
            foreach (string input in inputs)
            {
                args.Add("-i");
                args.Add(input);
            }

            if (inputs.Count > 1)
            {
                args.Add("-filter_threads");
                args.Add("1");
                args.Add("-filter_complex_threads");
                args.Add("1");
                args.Add("-filter_complex");
                args.Add($"amix=inputs={inputs.Count}:duration=longest:normalize=0,volume=-3dB,volumedetect,alimiter=limit=0.95:level=disabled");
            }

            args.AddRange(["-c:a", "libopus", "-b:a", "192k", "-compression_level", "10", "-ar", "48000"]);
            foreach (var (k, v) in tags)
            {
                if (string.IsNullOrEmpty(v)) continue;
                args.Add("-metadata");
                args.Add($"{k}={v}");
            }

            args.AddRange(["-f", "ogg", dst]);
            RunFfmpeg(ffmpeg, args, ct);
            return piece.DurationSeconds;
        }
        finally
        {
            foreach (string path in inputs)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
            }
        }
    }

    private static (Dictionary<uint, List<ScoreGainCurve>>? Curves, Dictionary<uint, List<ScoreFilterMod>>? Filters)
        LoadScoreAutomation(string rpfPath)
    {
        try
        {
            var cfg = new ScoreCatalogBuilder.Config(rpfPath);
            var curves = ScoreCatalogBuilder.LoadAllClipCurves(cfg, rpfPath);
            var filters = ScoreCatalogBuilder.LoadAllClipFilters(cfg);
            return (curves, filters);
        }
        catch
        {
            return (null, null);
        }
    }

    private static List<object?> BuildScoreClipEntry(
        long pos,
        long startF,
        long durF,
        int isLoop,
        double gain,
        long fadeInF,
        long stemFrames,
        string stemName,
        uint clipHash,
        Dictionary<uint, List<ScoreGainCurve>>? clipCurves,
        Dictionary<uint, List<ScoreFilterMod>>? clipFilters,
        long xfadeInFrames,
        long xfadeOutFrames)
    {
        var entry = new List<object?>
        {
            "s/" + pos.ToString("x"),
            startF,
            durF,
            isLoop,
            gain,
            fadeInF,
            stemFrames,
            stemName,
        };

        List<object?>? serializedCurves = null;
        if (clipHash != 0 && clipCurves is not null && clipCurves.TryGetValue(clipHash, out var cList) && cList.Count > 0)
        {
            foreach (var cv in cList)
            {
                if (!cv.IsVolumeDb && !cv.IsLpfCutoff && !cv.IsHpfCutoff) continue;
                serializedCurves ??= [];
                var pts = cv.Curve.Points.Select(p => (object?)new List<double> { Math.Round(p.T, 5), Math.Round(p.V, 5) }).ToList();
                var mids = cv.Curve.MidPoints.Select(p => (object?)new List<double> { Math.Round(p.T, 5), Math.Round(p.V, 5) }).ToList();
                serializedCurves.Add(new Dictionary<string, object?>
                {
                    ["m"] = cv.Mode,
                    ["p"] = cv.ParamKind,
                    ["f"] = cv.Flags,
                    ["o"] = Math.Round(cv.OffsetSeconds, 5),
                    ["l"] = Math.Round(cv.LoopStartSeconds, 5),
                    ["t0"] = Math.Round(cv.Curve.StartSeconds, 5),
                    ["t1"] = Math.Round(cv.Curve.EndSeconds, 5),
                    ["pts"] = pts,
                    ["mid"] = mids,
                });
            }
        }

        List<object?>? serializedFilters = null;
        if (clipHash != 0 && clipFilters is not null && clipFilters.TryGetValue(clipHash, out var fList) && fList.Count > 0)
        {
            foreach (var fm in fList)
            {
                if (fm.Mode is not (0 or 1)) continue;
                serializedFilters ??= [];
                serializedFilters.Add(new List<object?> { fm.Mode, Math.Round(fm.CutoffHz, 2), Math.Round(fm.ResonanceQ, 4) });
            }
        }

        bool hasExtras = clipHash != 0 || serializedCurves is not null || serializedFilters is not null
            || xfadeInFrames > 0 || xfadeOutFrames > 0;
        if (hasExtras)
        {
            entry.Add(clipHash); // index 8
            entry.Add(serializedCurves); // index 9
            entry.Add(serializedFilters); // index 10
            entry.Add(xfadeInFrames > 0 || xfadeOutFrames > 0
                ? new List<long> { xfadeInFrames, xfadeOutFrames }
                : null); // index 11
        }

        return entry;
    }
}
