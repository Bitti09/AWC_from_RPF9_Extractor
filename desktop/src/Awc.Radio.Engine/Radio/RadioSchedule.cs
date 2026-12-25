using System.Text;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;

namespace Awc.Radio.Engine.Radio;

[Flags]
public enum RadioContentFlags
{
    None = 0,
    Adverts = 1 << 0,
    News = 1 << 1,
    DjTalk = 1 << 2,
    TalkShows = 1 << 3,
    Jingles = 1 << 4,
    Default = DjTalk | Jingles,
    All = Adverts | News | DjTalk | TalkShows | Jingles,
}

public readonly record struct ScheduledFade(double StartSeconds, double DurationSeconds, int CurveShape);

public readonly record struct ScheduledVoiceOverlay(double StartInItemSeconds, DjSpeechClip Clip);

public sealed class ScheduledRadioItem
{
    public long UtcDayNumber { get; init; }
    public double DayStartSeconds { get; init; }
    public double OnAirSeconds { get; init; }
    public double UnixStartSeconds => UtcDayNumber * RadioStationSchedule.SecondsPerDay + DayStartSeconds;
    public double UnixEndSeconds => UtcDayNumber * RadioStationSchedule.SecondsPerDay + Math.Min(DayStartSeconds + OnAirSeconds, RadioStationSchedule.SecondsPerDay);
    public string Kind { get; init; } = "song"; // song | show | jingle | talk | ad | news
    public string Category { get; init; } = "music";
    public RadioTrackEntry Track { get; init; } = new();
    public ScheduledFade? FadeIn { get; init; }
    public ScheduledFade? FadeOut { get; init; }

    public bool IsSpeech =>
        Kind is "talk" or "ad" or "news" or "show"
        || Category.StartsWith("dj_banter", StringComparison.OrdinalIgnoreCase)
        || Category.StartsWith("show", StringComparison.OrdinalIgnoreCase);
}

public sealed record LiveEpgEntry(
    DateTimeOffset LocalStartTime,
    string Kind,
    string Title,
    string Artist,
    double DurationSeconds,
    bool IsCurrent)
{
    public string ActiveGlyph => IsCurrent ? "▶" : string.Empty;

    public string DurationText
    {
        get
        {
            int s = Math.Max(0, (int)Math.Round(DurationSeconds));
            return $"{s / 60}:{s % 60:D2}";
        }
    }
}

/// <summary>
/// High-fidelity deterministic UTC daily radio schedule engine matching <c>radio/awc_radio.py</c>
/// and <c>Schedule.java</c> 1:1:
/// - IEEE CRC32 hashing (<c>zlib.crc32</c>) for cross-device timetable parity
/// - Full archive <c>rules.table</c> weighted state machine (<c>s</c> cooldown, <c>c</c> run-length, <c>h</c> local half-hour)
/// - Exact <c>rules.history</c> repeat-avoidance and <c>rules.sequence</c> ordered talk-show pools
/// - Exact archive <c>rules.mix</c> transition overlaps, cue-ins, and fade curves with speech protection
/// - Exact <c>GetVoices</c> (50% intro, 33% outro, 80% advert/news lead-ins) and <c>GetTalkOverSpans</c> cross-item ducking
/// - Exact <c>GetMusicBed</c> and <c>GetSegmentAt</c> (live DJ mix chapters)
/// </summary>
public sealed class RadioStationSchedule
{
    public const double SecondsPerDay = 86_400.0;
    public const double SpokenFromSeconds = 25.0;
    public const int DjIntroChancePercent = 50;
    public const int DjOutroChancePercent = 35;
    public const int DjBeforeAdsChancePercent = 70;

    private static readonly uint[] CrcTable = BuildCrc32Table();

    private readonly RadioStationDefinition _station;
    private readonly IReadOnlyList<RadioTrackEntry> _newsPool;
    private readonly Dictionary<long, List<ScheduledRadioItem>> _dayCache = [];
    private readonly Dictionary<string, List<(string Kind, RadioTrackEntry Track, RadioContentFlags Needed)>> _pools = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hostedNightTracks = new(StringComparer.Ordinal);
    private readonly bool _isTalkStation;

    public RadioContentFlags ContentFlags { get; set; } = RadioContentFlags.Default;
    public double ClubCrossfadeSeconds { get; set; } = 3.0;
    public bool DjOverSongs { get; set; }

    public RadioStationSchedule(
        RadioStationDefinition station,
        IReadOnlyList<RadioTrackEntry>? newsPool = null,
        RadioContentFlags contentFlags = RadioContentFlags.Default,
        double clubCrossfadeSeconds = 3.0,
        bool djOverSongs = false)
    {
        _station = station;
        _newsPool = newsPool ?? [];
        ContentFlags = contentFlags;
        ClubCrossfadeSeconds = Math.Clamp(clubCrossfadeSeconds, 0.0, 12.0);
        DjOverSongs = djOverSongs;
        _isTalkStation = station.Rules?.IsTalkRadio == true || station.Songs.Any(s => s.IsShow && !s.IsDjSet);

        if (station.Rules is not null)
        {
            BuildRulePools(station, _newsPool);
        }
    }

    public void InvalidateCache() => _dayCache.Clear();

    /// <summary>
    /// IEEE CRC32 matching Python <c>zlib.crc32("|".join(parts).encode("utf-8"))</c>.
    /// </summary>
    public static uint Crc32Hash(params object[] parts)
    {
        byte[] data = Encoding.UTF8.GetBytes(string.Join('|', parts));
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    /// <summary>
    /// Returns the active chapter inside a long radio mix at <paramref name="positionSeconds"/>, or null.
    /// </summary>
    public static MixChapter? GetSegmentAt(RadioTrackEntry track, double positionSeconds)
    {
        if (track.Chapters.Count == 0)
        {
            return null;
        }

        MixChapter? active = null;
        foreach (var ch in track.Chapters)
        {
            if (ch.StartSeconds <= positionSeconds)
            {
                active = ch;
            }
            else
            {
                break;
            }
        }
        return active;
    }

    public List<ScheduledRadioItem> GetItemsFrom(DateTimeOffset utcNow, int count)
    {
        double unix = utcNow.ToUnixTimeSeconds() + utcNow.Millisecond / 1000.0;
        long d = (long)Math.Floor(unix / SecondsPerDay);
        var dayItems = GetDaySchedule(d);
        var result = new List<ScheduledRadioItem>(count);
        if (dayItems.Count == 0)
        {
            return result;
        }

        double secOfDay = unix - d * SecondsPerDay;
        int i = FindItemIndexAt(dayItems, secOfDay);
        while (result.Count < count)
        {
            if (i >= dayItems.Count)
            {
                d++;
                dayItems = GetDaySchedule(d);
                i = 0;
                if (dayItems.Count == 0) break;
            }
            result.Add(dayItems[i++]);
        }
        return result;
    }

    public (ScheduledRadioItem? Item, double OffsetSeconds) GetCurrentItem(DateTimeOffset utcNow)
    {
        var list = GetItemsFrom(utcNow, 1);
        if (list.Count == 0)
        {
            return (null, 0.0);
        }

        var chosen = list[0];
        double unix = utcNow.ToUnixTimeSeconds() + utcNow.Millisecond / 1000.0;
        double offset = Math.Max(0.0, unix - chosen.UnixStartSeconds);
        return (chosen, offset);
    }

    /// <summary>
    /// Port of <c>Schedule.voices()</c>: determines exact DJ intro, outro, or advert/news lead-in overlays
    /// for <paramref name="item"/> using its AWC <c>0xBD</c> DJ windows.
    /// </summary>
    public List<ScheduledVoiceOverlay> GetVoices(ScheduledRadioItem item)
    {
        var result = new List<ScheduledVoiceOverlay>();
        if (!DjOverSongs || item.Kind != "song")
        {
            return result;
        }

        var tr = item.Track;
        if (tr.DjIntroWindow is null && tr.DjOutroWindow is null)
        {
            return result;
        }

        uint h = Crc32Hash(_station.Name, "dj", (long)item.UnixStartSeconds, tr.Key);
        double length = item.OnAirSeconds;

        // 1. DJ Intro (50% chance)
        if (tr.DjIntroWindow is { Lines.Count: > 0 } intro && (h % 100) < DjIntroChancePercent)
        {
            var clip = intro.Lines[(int)((h >> 8) % (uint)intro.Lines.Count)];
            double minStart = item.FadeIn is { } fi ? fi.StartSeconds + fi.DurationSeconds : 0.0;
            if (intro.StartSeconds >= minStart && intro.StartSeconds + clip.DurationSeconds <= length)
            {
                result.Add(new ScheduledVoiceOverlay(intro.StartSeconds, clip));
            }
        }

        // 2. DJ Outro (33% chance) or Advert/News lead-in (80% chance)
        if (tr.DjOutroWindow is { Lines.Count: > 0 } outro)
        {
            IReadOnlyList<DjSpeechClip> lines = outro.Lines;
            int chance = DjOutroChancePercent;

            if (!_hostedNightTracks.Contains(tr.Key))
            {
                var nextTwo = GetItemsFrom(DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor((item.UnixStartSeconds + 0.01) * 1000.0)), 2);
                if (nextTwo.Count >= 2)
                {
                    string followingKind = nextTwo[1].Kind;
                    var leadPool = followingKind == "ad" ? _station.DjToAds : followingKind == "news" ? _station.DjToNews : [];
                    double maxDur = outro.EndSeconds - outro.StartSeconds + 0.6;
                    var fitting = leadPool.Where(c => c.DurationSeconds <= maxDur).ToList();
                    if (fitting.Count > 0)
                    {
                        lines = fitting;
                        chance = DjBeforeAdsChancePercent;
                    }
                }
            }

            if (((h >> 16) % 100) < chance)
            {
                var clip = lines[(int)((h >> 20) % (uint)lines.Count)];
                bool clearOfIntro = result.Count == 0
                    || outro.StartSeconds >= result[0].StartInItemSeconds + result[0].Clip.DurationSeconds + 1.0;
                if (clearOfIntro && outro.StartSeconds + clip.DurationSeconds <= length)
                {
                    result.Add(new ScheduledVoiceOverlay(outro.StartSeconds, clip));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Port of <c>Schedule.talk_over()</c>: returns all relative <c>(start, end)</c> spans (in seconds of
    /// <paramref name="item"/>) where overlapping neighboring jingles, adverts, news, talk, or another song's DJ
    /// lines bleed over this song so the music ducks smoothly under them.
    /// </summary>
    public List<(double StartSeconds, double EndSeconds)> GetTalkOverSpans(ScheduledRadioItem item)
    {
        var spans = new List<(double, double)>();
        if (item.Kind != "song" || _isTalkStation)
        {
            return spans;
        }

        var around = new List<ScheduledRadioItem>();
        double at = item.UnixStartSeconds;
        for (int k = 0; k < 2; k++)
        {
            var prev = GetItemsFrom(DateTimeOffset.FromUnixTimeMilliseconds((long)((at - 0.001) * 1000.0)), 1);
            if (prev.Count == 0 || prev[0].UnixStartSeconds >= at) break;
            around.Add(prev[0]);
            at = prev[0].UnixStartSeconds;
        }

        var after = GetItemsFrom(DateTimeOffset.FromUnixTimeMilliseconds((long)((item.UnixStartSeconds + 0.001) * 1000.0)), 4);
        for (int k = 1; k < after.Count; k++)
        {
            around.Add(after[k]);
        }

        foreach (var other in around)
        {
            if (other.Kind != "song")
            {
                AddClippedSpan(spans, item.UnixStartSeconds, item.UnixEndSeconds, other.UnixStartSeconds, other.UnixEndSeconds);
            }
            else if (DjOverSongs)
            {
                foreach (var ov in GetVoices(other))
                {
                    double a = other.UnixStartSeconds + ov.StartInItemSeconds;
                    double b = a + ov.Clip.DurationSeconds;
                    AddClippedSpan(spans, item.UnixStartSeconds, item.UnixEndSeconds, a, b);
                }
            }
        }

        spans.Sort((x, y) => x.Item1.CompareTo(y.Item1));
        return spans;
    }

    /// <summary>
    /// Port of <c>Schedule.bed_of()</c>: deterministic music bed under DJ talk / jingles flagged with <c>NeedsMusicBed</c>.
    /// </summary>
    public RadioTrackEntry? GetMusicBed(ScheduledRadioItem item)
    {
        if (_station.MusicBeds.Count == 0 || !item.Track.NeedsMusicBed || item.Kind is not ("talk" or "jingle"))
        {
            return null;
        }

        uint h = Crc32Hash(_station.Name, "bed", (long)item.UnixStartSeconds, item.Track.Key);
        return _station.MusicBeds[(int)(h % (uint)_station.MusicBeds.Count)];
    }

    public List<LiveEpgEntry> GetUpcomingEpg(DateTimeOffset nowLocal, int maxItems = 25)
    {
        var utcNow = nowLocal.ToUniversalTime();
        var upcoming = GetItemsFrom(utcNow, maxItems);
        var epg = new List<LiveEpgEntry>(upcoming.Count);
        double unixNow = utcNow.ToUnixTimeSeconds() + utcNow.Millisecond / 1000.0;

        foreach (var it in upcoming)
        {
            var localStart = DateTimeOffset.FromUnixTimeMilliseconds((long)(it.UnixStartSeconds * 1000.0)).ToOffset(nowLocal.Offset);
            bool isCurrent = unixNow >= it.UnixStartSeconds && unixNow < it.UnixEndSeconds;
            string title = FriendlyTitle(it.Track.Title, it.Kind);
            string artist = it.Track.Artist;

            if (isCurrent && it.Track.Chapters.Count > 0)
            {
                var seg = GetSegmentAt(it.Track, unixNow - it.UnixStartSeconds);
                if (seg is not null)
                {
                    title = seg.Title;
                    artist = seg.Artist;
                }
            }

            epg.Add(new LiveEpgEntry(localStart, it.Kind, title, artist, it.OnAirSeconds, isCurrent));
        }

        return epg;
    }

    public List<ScheduledRadioItem> GetDaySchedule(long utcDayNumber)
    {
        if (_dayCache.TryGetValue(utcDayNumber, out var cached))
        {
            return cached;
        }

        if (_dayCache.Count >= 4)
        {
            _dayCache.Clear();
        }

        var built = _station.Rules is { Table.Count: > 0 } && _pools.Count > 0
            ? BuildRuledDaySchedule(utcDayNumber)
            : BuildPlainDaySchedule(utcDayNumber);

        _dayCache[utcDayNumber] = built;
        return built;
    }

    private void BuildRulePools(RadioStationDefinition station, IReadOnlyList<RadioTrackEntry> newsPool)
    {
        var rules = station.Rules!;
        var allTracks = station.Songs
            .Concat(station.Jingles)
            .Concat(station.Talk)
            .Concat(station.Adverts)
            .GroupBy(t => t.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var (cat, keys) in rules.Pools)
        {
            var list = new List<(string, RadioTrackEntry, RadioContentFlags)>();
            foreach (string key in keys)
            {
                if (!allTracks.TryGetValue(key, out var tr)) continue;
                string kind = RadioCategorySets.SongCategories.Contains(cat)
                    ? "song"
                    : (cat.Equals("advert", StringComparison.OrdinalIgnoreCase) || rules.AdvertKeys.Contains(key))
                        ? "ad"
                        : (RadioCategorySets.TalkCategories.Contains(cat) || tr.DurationSeconds > SpokenFromSeconds ? "talk" : "jingle");
                list.Add((kind, tr, RequiredSwitches(cat, kind, rules.IsTalkRadio)));
            }
            if (list.Count > 0)
            {
                _pools[cat] = list;
            }
        }

        if (station.HasNews && newsPool.Count > 0)
        {
            _pools["news"] = newsPool.OrderBy(n => n.Key, StringComparer.Ordinal)
                .Select(n => ("news", n, RadioContentFlags.News))
                .ToList();
        }

        if (rules.Pools.ContainsKey("showintro_night"))
        {
            foreach (string c in new[] { "music_night", "music_night2" })
            {
                if (rules.Pools.TryGetValue(c, out var nightKeys))
                {
                    foreach (string k in nightKeys) _hostedNightTracks.Add(k);
                }
            }
        }
    }

    private static RadioContentFlags RequiredSwitches(string category, string kind, bool talkRadio)
    {
        if (kind == "song") return RadioContentFlags.None; // always on
        if (kind == "ad") return RadioContentFlags.Adverts;
        if (kind == "news") return RadioContentFlags.News;
        if (talkRadio) return kind == "jingle" ? RadioContentFlags.Jingles : RadioContentFlags.None;
        if (category.StartsWith("dj_banter", StringComparison.OrdinalIgnoreCase))
        {
            if (category.Equals("dj_banter_from_ads", StringComparison.OrdinalIgnoreCase))
                return RadioContentFlags.DjTalk | RadioContentFlags.Adverts;
            if (category.Equals("dj_banter_from_news", StringComparison.OrdinalIgnoreCase))
                return RadioContentFlags.DjTalk | RadioContentFlags.News;
            return RadioContentFlags.DjTalk;
        }
        if (category.StartsWith("show", StringComparison.OrdinalIgnoreCase) || RadioCategorySets.TalkCategories.Contains(category))
        {
            return RadioContentFlags.TalkShows;
        }
        return kind == "talk" ? RadioContentFlags.TalkShows : RadioContentFlags.Jingles;
    }

    private List<ScheduledRadioItem> BuildRuledDaySchedule(long day)
    {
        var rules = _station.Rules!;
        var heard = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var rows in rules.Table.Values)
        {
            foreach (var row in rows)
            {
                foreach (var f in row.Factors)
                {
                    if (f.Kind == "s" && !string.IsNullOrEmpty(f.Category))
                    {
                        heard[f.Category] = -(Crc32Hash(_station.Name, day, "heard", f.Category) % 3600u);
                    }
                }
            }
        }

        var items = new List<ScheduledRadioItem>();
        var recent = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var place = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string current = string.Empty;
        string aired = string.Empty;
        string previousKey = string.Empty;
        int run = 0;
        double now = 0.0;
        int step = 0;
        int passed = 0;

        while (_pools.Count > 0)
        {
            HashSet<string>? allowed = null;
            if (passed >= 20)
            {
                allowed = _pools
                    .Where(kv => kv.Value.Any(x => (x.Needed & ContentFlags) == x.Needed))
                    .Select(kv => kv.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (allowed.Count == 0) break;
            }

            double localHalfHour = GetLocalHalfHour(day * SecondsPerDay + now);
            string category = PickNextCategory(rules, day, step, current, run, heard, now, localHalfHour, allowed);
            if (!_pools.TryGetValue(category, out var pool) || pool.Count == 0)
            {
                break;
            }

            if (allowed is not null)
            {
                pool = pool.Where(x => (x.Needed & ContentFlags) == x.Needed).ToList();
                if (pool.Count == 0) break;
            }

            (string kind, RadioTrackEntry tr, RadioContentFlags needed) chosen;
            if (rules.Sequence.Contains(category))
            {
                if (!place.TryGetValue(category, out int at))
                {
                    at = (int)(Crc32Hash(_station.Name, day, "order", category) % (uint)pool.Count);
                }
                chosen = pool[at % pool.Count];
                place[category] = at + 1;
            }
            else
            {
                int keep = Math.Min(rules.History.GetValueOrDefault(category, pool.Count * 2 / 3), Math.Max(0, pool.Count - 1));
                if (!recent.TryGetValue(category, out var lastList))
                {
                    lastList = [];
                    recent[category] = lastList;
                }

                var free = pool.Where(x => !lastList.Contains(x.Track.Key)).ToList();
                if (free.Count == 0) free = pool;
                var nonPrev = free.Where(x => x.Track.Key != previousKey).ToList();
                if (nonPrev.Count > 0) free = nonPrev;

                chosen = free[(int)(Crc32Hash(_station.Name, day, "item", category, step) % (uint)free.Count)];
                lastList.Add(chosen.tr.Key);
                if (lastList.Count > keep)
                {
                    lastList.RemoveRange(0, lastList.Count - keep);
                }
            }

            step++;
            if ((chosen.needed & ContentFlags) != chosen.needed)
            {
                passed++;
            }
            else
            {
                passed = 0;
                if (!TryAppendItem(items, day, chosen.kind, chosen.tr, step, aired, category))
                {
                    break;
                }
                now = items[^1].DayStartSeconds + Math.Max(1.0, chosen.tr.DurationSeconds);
                previousKey = chosen.tr.Key;
                aired = category;
                if (now >= SecondsPerDay) break;
            }

            run = category.Equals(current, StringComparison.OrdinalIgnoreCase) ? run + 1 : 1;
            current = category;
            heard[category] = now;
        }

        return items;
    }

    private string PickNextCategory(
        StationProgrammeRules rules,
        long day,
        int step,
        string current,
        int run,
        Dictionary<string, double> heard,
        double now,
        double localHalfHour,
        HashSet<string>? allowed)
    {
        void EvaluateRows(List<RuleRow>? rows, List<(string Category, double Weight)> target)
        {
            if (rows is null) return;
            foreach (var row in rows)
            {
                if (!_pools.ContainsKey(row.FollowerCategory)) continue;
                if (allowed is not null && !allowed.Contains(row.FollowerCategory)) continue;

                double w = 1.0;
                foreach (var f in row.Factors)
                {
                    double val = f.Kind switch
                    {
                        "s" => f.Curve?.Evaluate(now - heard.GetValueOrDefault(f.Category, -1e9)) ?? 1.0,
                        "c" => f.Curve?.Evaluate(f.Category.Equals(current, StringComparison.OrdinalIgnoreCase) ? run : 0) ?? 1.0,
                        "h" => f.Curve?.Evaluate(localHalfHour) ?? 1.0,
                        _ => f.ConstantValue,
                    };
                    w *= Math.Max(0.0, val);
                    if (w <= 0.0) break;
                }

                if (w > 0.0)
                {
                    target.Add((row.FollowerCategory, w));
                }
            }
        }

        var weighted = new List<(string Category, double Weight)>();
        if (rules.Table.TryGetValue(current, out var primaryRows) && primaryRows.Count > 0)
        {
            EvaluateRows(primaryRows, weighted);
        }
        if (weighted.Count == 0 && !string.IsNullOrEmpty(current) && rules.Table.TryGetValue(string.Empty, out var fallbackRows))
        {
            EvaluateRows(fallbackRows, weighted);
        }

        if (weighted.Count == 0)
        {
            var poolKeys = (allowed ?? _pools.Keys.AsEnumerable()).ToList();
            foreach (string pref in new[] { "music", "music_night", "music_dj2" })
            {
                if (poolKeys.Contains(pref, StringComparer.OrdinalIgnoreCase))
                {
                    return poolKeys.First(k => k.Equals(pref, StringComparison.OrdinalIgnoreCase));
                }
            }
            poolKeys.Sort(StringComparer.Ordinal);
            return poolKeys[(int)(Crc32Hash(_station.Name, day, "any", step) % (uint)poolKeys.Count)];
        }

        double total = weighted.Sum(x => x.Weight);
        double pick = (Crc32Hash(_station.Name, day, "next", step) / 4294967296.0) * total;
        foreach (var (cat, w) in weighted)
        {
            pick -= w;
            if (pick < 0.0) return cat;
        }

        return weighted[^1].Category;
    }

    private List<ScheduledRadioItem> BuildPlainDaySchedule(long day)
    {
        var items = new List<ScheduledRadioItem>();
        var songs = _station.Songs.OrderBy(s => s.Key, StringComparer.Ordinal).ToList();
        if (songs.Count == 0) return items;
        var jingles = _station.Jingles.OrderBy(j => j.Key, StringComparer.Ordinal).ToList();

        int passNum = 0;
        int jingleNum = 0;
        int sinceJingle = 0;
        int nextJingleAfter = 2 + (int)(Crc32Hash(_station.Name, day, "target", 0) % 3u);
        string? lastSongKey = null;
        string? lastJingleKey = null;

        while (true)
        {
            passNum++;
            // Match Python's sort(key=..., reverse=True) + deck.pop() == ascending hash order
            var deck = songs
                .OrderBy(s => Crc32Hash(_station.Name, day, passNum, s.Key))
                .ToList();
            if (deck.Count > 1 && deck[0].Key == lastSongKey)
            {
                (deck[0], deck[^1]) = (deck[^1], deck[0]);
            }

            foreach (var song in deck)
            {
                string kind = _isTalkStation ? "show" : "song";
                if (!TryAppendItem(items, day, kind, song, items.Count, "music", "music"))
                {
                    return items;
                }
                lastSongKey = song.Key;
                sinceJingle++;

                if (ContentFlags.HasFlag(RadioContentFlags.Jingles) && jingles.Count > 0 && sinceJingle >= nextJingleAfter)
                {
                    var jPool = jingles.Count > 1 && lastJingleKey is not null
                        ? jingles.Where(x => x.Key != lastJingleKey).ToList()
                        : jingles;
                    jingleNum++;
                    var j = jPool[(int)(Crc32Hash(_station.Name, day, "jingle", jingleNum) % (uint)jPool.Count)];
                    if (!TryAppendItem(items, day, "jingle", j, items.Count, "music", "jingle"))
                    {
                        return items;
                    }
                    lastJingleKey = j.Key;
                    sinceJingle = 0;
                    nextJingleAfter = 2 + (int)(Crc32Hash(_station.Name, day, "target", jingleNum) % 3u);
                }
            }
        }
    }

    private bool TryAppendItem(
        List<ScheduledRadioItem> items,
        long day,
        string kind,
        RadioTrackEntry track,
        int step,
        string beforeCategory,
        string category)
    {
        double sec = Math.Max(1.0, track.DurationSeconds);
        double start = 0.0;
        ScheduledFade? fadeIn = null;

        if (items.Count > 0)
        {
            var prev = items[^1];
            double before = prev.OnAirSeconds;
            double began = prev.DayStartSeconds;
            start = began + before;
            double play = before;
            ScheduledFade? prevFadeOut = null;

            if (_station.Rules?.Transitions is { Count: > 0 } trans)
            {
                if (TryPickTransition(trans, beforeCategory, category, day, items.Count, out var rule))
                {
                    double end = began + Math.Max(0.5 * before, before + rule.MoveMs / 1000.0);
                    double cue = track.CueInSeconds;
                    double lead = Math.Max(rule.StartOffsetMs / 1000.0, -0.5 * sec);
                    start = Math.Max(end + lead - cue, began + Math.Max(1.0, 0.5 * before));
                    play = end - began;

                    if (rule.OutFadeMs > 0)
                    {
                        double len = Math.Min(rule.OutFadeMs / 1000.0, play);
                        prevFadeOut = new ScheduledFade(play - len, len, rule.OutShape);
                    }
                    if (rule.InFadeMs > 0)
                    {
                        fadeIn = new ScheduledFade(cue, Math.Min(rule.InFadeMs / 1000.0, 0.5 * sec), rule.InShape);
                    }

                    // Speech protection: never fade speech, and never fade jingles against songs
                    bool prevSpeech = prev.IsSpeech;
                    bool curSpeech = kind is "talk" or "ad" or "news" or "show"
                                     || category.StartsWith("dj_banter", StringComparison.OrdinalIgnoreCase)
                                     || category.StartsWith("show", StringComparison.OrdinalIgnoreCase);
                    if (prev.Kind != "song" && (kind == "song" || prevSpeech)) prevFadeOut = null;
                    if (kind != "song" && (prev.Kind == "song" || curSpeech)) fadeIn = null;
                }
            }
            else if (kind == "song" && prev.Kind == "song" && !_isTalkStation && ClubCrossfadeSeconds > 0.0)
            {
                double overlap = Math.Min(ClubCrossfadeSeconds, Math.Min(0.25 * before, 0.25 * sec));
                if (overlap > 0.0)
                {
                    start = began + before - overlap;
                    prevFadeOut = new ScheduledFade(before - overlap, overlap, 1);
                    fadeIn = new ScheduledFade(0.0, overlap, 1);
                }
            }

            if (start >= SecondsPerDay) return false;
            items[^1] = new ScheduledRadioItem
            {
                UtcDayNumber = prev.UtcDayNumber,
                DayStartSeconds = prev.DayStartSeconds,
                OnAirSeconds = play,
                Kind = prev.Kind,
                Category = prev.Category,
                Track = prev.Track,
                FadeIn = prev.FadeIn,
                FadeOut = prevFadeOut,
            };
        }

        if (start >= SecondsPerDay) return false;
        items.Add(new ScheduledRadioItem
        {
            UtcDayNumber = day,
            DayStartSeconds = start,
            OnAirSeconds = Math.Min(sec, SecondsPerDay - start),
            Kind = kind,
            Category = category,
            Track = track,
            FadeIn = fadeIn,
        });

        return true;
    }

    private bool TryPickTransition(
        Dictionary<string, Dictionary<string, List<TransitionRule>>> trans,
        string beforeCat,
        string afterCat,
        long day,
        int step,
        out TransitionRule chosen)
    {
        chosen = default;
        if (!trans.TryGetValue(beforeCat, out var byAfter)) return false;
        if (!byAfter.TryGetValue(afterCat, out var rules) && !byAfter.TryGetValue(string.Empty, out rules)) return false;
        if (rules.Count == 0) return false;

        long totalWeight = rules.Sum(r => Math.Max(1, r.Weight));
        long pick = (long)(Crc32Hash(_station.Name, day, "mix", step) % (ulong)totalWeight);
        foreach (var r in rules)
        {
            pick -= Math.Max(1, r.Weight);
            if (pick < 0)
            {
                chosen = r;
                return true;
            }
        }
        chosen = rules[0];
        return true;
    }

    private static string FriendlyTitle(string rawTitle, string kind)
    {
        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            return rawTitle;
        }

        return kind switch
        {
            "talk" => "DJ Talk",
            "jingle" => "Station Ident",
            "ad" => "Advert",
            "news" => "News Bulletin",
            "show" => "Talk Show",
            _ => "Track",
        };
    }

    private static int FindItemIndexAt(List<ScheduledRadioItem> items, double secOfDay)
    {
        int lo = 0, hi = items.Count - 1, best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (items[mid].DayStartSeconds <= secOfDay)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    private static void AddClippedSpan(List<(double, double)> spans, double itemStart, double itemEnd, double a, double b)
    {
        double ca = Math.Max(a, itemStart);
        double cb = Math.Min(b, itemEnd);
        if (cb - ca > 0.05)
        {
            spans.Add((ca - itemStart, cb - itemStart));
        }
    }

    private static double GetLocalHalfHour(double unixSeconds)
    {
        var local = DateTimeOffset.FromUnixTimeSeconds((long)Math.Floor(unixSeconds)).ToLocalTime();
        return local.Hour + (local.Minute >= 30 ? 0.5 : 0.0);
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }
}
