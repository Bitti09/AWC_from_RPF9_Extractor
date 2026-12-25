namespace Awc.Plugin.Rage.GameData;

/// <summary>
/// Radio station track categories matching <c>extractor/awc_gamedata.py</c>.
/// </summary>
public enum RadioCategory
{
    Songs,
    DjSet,
    DjIntrosOutros,
    Adverts,
    Jingles,
    DjTalk,
    ShowIntrosOutros,
    MusicBeds,
    TalkAndNews,
    Other,
}

/// <summary>
/// A single game transition rule from the archive's audio config (<c>gamedata.parse_rules</c>):
/// <c>[weight, moveMs, outMs, outShape, startMs, inMs, inShape]</c>.
/// </summary>
public readonly record struct TransitionRule(
    int Weight,
    int MoveMs,
    int OutFadeMs,
    int OutShape,
    int StartOffsetMs,
    int InFadeMs,
    int InShape);

/// <summary>
/// A curve from the archive's audio config: either piecewise-linear <c>[x, y]</c> points
/// or a 1-based lookup table by consecutive item count.
/// </summary>
public sealed class RuleCurve
{
    public List<double[]>? Points { get; set; }
    public List<double>? Table { get; set; }

    public double Evaluate(double x)
    {
        if (Table is { Count: > 0 })
        {
            int idx = Math.Clamp((int)x - 1, 0, Table.Count - 1);
            return Table[idx];
        }

        if (Points is not { Count: > 0 })
        {
            return 1.0;
        }

        if (x <= Points[0][0])
        {
            return Points[0][1];
        }

        int i = 0;
        while (i + 1 < Points.Count && Points[i + 1][0] <= x)
        {
            i++;
        }

        if (i + 1 >= Points.Count)
        {
            return Points[^1][1];
        }

        double x0 = Points[i][0], y0 = Points[i][1];
        double x1 = Points[i + 1][0], y1 = Points[i + 1][1];
        if (Math.Abs(x1 - x0) < 1e-9)
        {
            return y0;
        }

        return y0 + (y1 - y0) * (x - x0) / (x1 - x0);
    }
}

/// <summary>
/// One weighting factor inside a station's programme rule row:
/// constant float, <c>"s"</c> (seconds since category heard), <c>"c"</c> (consecutive count), or <c>"h"</c> (local half-hour).
/// </summary>
public sealed class RuleFactor
{
    public string Kind { get; set; } = "const"; // "const" | "s" | "c" | "h"
    public double ConstantValue { get; set; } = 1.0;
    public string Category { get; set; } = string.Empty;
    public RuleCurve? Curve { get; set; }
}

/// <summary>
/// One candidate follower row in <c>rules["table"][afterCategory]</c>.
/// </summary>
public sealed class RuleRow
{
    public string FollowerCategory { get; set; } = string.Empty;
    public List<RuleFactor> Factors { get; set; } = [];
}

/// <summary>
/// A single DJ speech clip inside a speech container (<c>[bankBaseOffset, streamIndex, durationSeconds]</c>).
/// <c>ItemLength</c> is the length of the containing bank item (<c>index["items"][base]["length"]</c>).
/// </summary>
public sealed record DjSpeechClip(long BankOffset, int StreamIndex, double DurationSeconds, short Headroom = 0, long ItemLength = 0);

/// <summary>
/// An AWC <c>0xBD</c> DJ talk window (<c>i</c> = intro or <c>o</c> = outro) with the speech lines that fit inside it.
/// </summary>
public sealed class DjWindowLines
{
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public List<DjSpeechClip> Lines { get; set; } = [];
}

/// <summary>
/// A chapter marker inside a long radio mix (from AWC <c>0xBD</c> <c>trackid</c> events + <c>data.rpf</c>).
/// </summary>
public sealed record MixChapter(double StartSeconds, string Title, string Artist);

/// <summary>
/// One part of a multi-part recording (talk show / DJ set): <c>[bankBaseOffset, streamIndex]</c> with the
/// length of the containing item (<c>index["items"][base]["length"]</c> in Python).
/// </summary>
public sealed record RadioPartRef(long BaseOffset, int StreamIndex, long Length);

/// <summary>
/// Metadata for a single radio track/clip (from archive scan + gamedata + credits/data.rpf + 0xBD cues).
/// Supports multi-part shows/sets (<see cref="Parts"/>), multi-layer stems (<see cref="Stems"/>),
/// and mix cuts (<see cref="Cut"/>).
/// </summary>
public sealed class RadioTrackEntry
{
    public string Key
    {
        get
        {
            string k = $"{BaseOffset}_{StreamIndex}";
            if (Parts.Count > 1) k += $"x{Parts.Count}";
            if (Cut.Count >= 2 && Cut[1] > Cut[0]) k += $"c{(int)Math.Round(Cut[0])}";
            if (Stems.Count > 1) k += $"s{Stems.Count}";
            return k;
        }
    }
    public long BaseOffset { get; set; }
    public long Length { get; set; }
    public int StreamIndex { get; set; }
    public uint StreamId { get; set; }
    public double DurationSeconds { get; set; }
    public string DurationText
    {
        get
        {
            int s = Math.Max(0, (int)Math.Round(DurationSeconds));
            return $"{s / 60}:{s % 60:D2}";
        }
    }
    public short Headroom { get; set; }
    public int Channels { get; set; } = 2;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;

    /// <summary>Python <c>name</c>: the episode name a podcast episode carries next to its <c>title</c>.</summary>
    public string EpisodeName { get; set; } = string.Empty;
    public string Station { get; set; } = string.Empty;
    public RadioCategory Category { get; set; } = RadioCategory.Songs;
    public string PoolCategory { get; set; } = "music";
    public double CueInSeconds { get; set; }
    public bool NeedsMusicBed { get; set; }
    public bool IsShow { get; set; }
    public bool IsDjSet { get; set; }
    public DjWindowLines? DjIntroWindow { get; set; }
    public DjWindowLines? DjOutroWindow { get; set; }
    public List<(double Start, double End)> DjWindows { get; set; } = [];
    public List<MixChapter> Chapters { get; set; } = [];

    /// <summary>Python <c>parts</c>: the recording is these streams joined end to end (talk show, DJ set).</summary>
    public List<RadioPartRef> Parts { get; set; } = [];

    /// <summary>Python <c>cut</c>: [start, end] seconds cut out of a long mix.</summary>
    public List<double> Cut { get; set; } = [];

    /// <summary>Python <c>stems</c>: stream indexes mixed together (multi-layer recording).</summary>
    public List<int> Stems { get; set; } = [];
}

/// <summary>
/// Full station programme &amp; transition rules parsed from <c>audio.rpf</c> audio config.
/// </summary>
public sealed class StationProgrammeRules
{
    public bool IsTalkRadio { get; set; }
    public Dictionary<string, List<RuleRow>> Table { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> History { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Python <c>rules["sequence"]</c>: ordered list — order matters in the signature.</summary>
    public List<string> Sequence { get; set; } = [];
    public Dictionary<string, List<string>> Pools { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Python <c>rules["ads"]</c>: ordered list of flagged advert keys.</summary>
    public List<string> AdvertKeys { get; set; } = [];
    public Dictionary<string, Dictionary<string, List<TransitionRule>>> Transitions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int AdvertsPerBreak { get; set; } = 3;
    public double MinMinutesBetweenAdverts { get; set; } = 8.0;
}

/// <summary>
/// Full radio station definition (34 stations: 18 music, 2 talk, clubs/venues, long mixes, Clubmixes).
/// </summary>
public sealed class RadioStationDefinition
{
    public string Name { get; set; } = string.Empty;
    public string LogoPath { get; set; } = string.Empty;
    public string AccentHex { get; set; } = "#2B5B84";
    public bool HasNews { get; set; }

    /// <summary>
    /// Python <c>awc_radio.add_venues</c>: a venue or club (shop, lobby, DJ set) rather than a radio station.
    /// The pack exporter writes these as playlist packs, not as station packs.
    /// </summary>
    public bool IsClubOrMix { get; set; }
    public StationProgrammeRules? Rules { get; set; }
    public List<RadioTrackEntry> Songs { get; set; } = [];
    public List<RadioTrackEntry> Jingles { get; set; } = [];
    public List<RadioTrackEntry> Talk { get; set; } = [];
    public List<RadioTrackEntry> Adverts { get; set; } = [];
    public List<RadioTrackEntry> MusicBeds { get; set; } = [];
    public List<DjSpeechClip> DjToAds { get; set; } = [];
    public List<DjSpeechClip> DjToNews { get; set; } = [];
}

/// <summary>
/// Podcast definition (5 podcasts, 20 episodes total).
/// </summary>
public sealed class PodcastDefinition
{
    public string Name { get; set; } = string.Empty;
    public string CoverPath { get; set; } = string.Empty;
    public List<RadioTrackEntry> Episodes { get; set; } = [];
}

/// <summary>
/// Complete radio index document (stations, podcasts, shared news bulletins, soundtrack album, jukebox).
/// </summary>
public sealed class RadioIndexDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<RadioStationDefinition> Stations { get; set; } = [];
    public List<PodcastDefinition> Podcasts { get; set; } = [];
    public List<RadioTrackEntry> News { get; set; } = [];
    public List<RadioTrackEntry> Album { get; set; } = [];
    public Dictionary<string, List<RadioTrackEntry>> Jukeboxes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class RadioCategorySets
{
    public static readonly HashSet<string> SongCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "music", "music_night", "music_night2", "music_dj2", "music_alt", "dj_set", "show",
    };

    public static readonly HashSet<string> TalkCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "showintro", "showintro_night", "showintro_dj2", "showoutro", "showoutro_night", "showoutro_dj2",
        "talk", "talk_night", "morning_talk", "segment", "news",
    };

    public static readonly HashSet<string> BedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "dj_banter", "dj_banter_night", "dj_banter_story", "dj_banter_from_ads", "dj_banter_from_news",
        "showintro", "showintro_night", "showintro_dj2", "showoutro", "showoutro_night", "showoutro_dj2",
    };
}
