using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Awc.Core;
using Awc.Plugin.Rage.Containers;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;

namespace Awc.Radio.Engine.Music;

/// <summary>
/// Full 1:1 port of <c>radio/awc_album.py</c>: 57-track deluxe soundtrack album matching
/// across radio stations, multi-stem menu music (<c>BY_SOUND</c>), and The Vault mix cut (<c>FROM_MIX</c>).
/// </summary>
public static partial class SoundtrackAlbum
{
    public const string Name = "Grand Theft Auto VI: The Album";
    public const string MixNote = " (from The Vault's mix)";

    public static readonly (int Disc, int Number, string Title, string Artist)[] Tracks =
    [
        (1, 1, "Starting From Zero (feat. Michael McDonald)", "Justice"),
        (1, 2, "That's It (feat. Future & Metro Boomin)", "Yung Lean"),
        (1, 3, "AHH YEA", "Playboi Carti"),
        (1, 4, "RHYNO", "Travis Scott"),
        (1, 5, "Sexy Magic", "CA7RIEL & Paco Amoroso, Fred again.., Etienne de Crécy & PinkPantheress"),
        (1, 6, "Flower In A Hurricane", "Justice, SZA, Tame Impala & King Gizzard & The Lizard Wizard"),
        (1, 7, "Go Easy", "Dua Lipa"),
        (1, 8, "Last Thing You Need", "Morgan Wallen"),
        (1, 9, "X", "JHAYCO"),
        (1, 10, "Suzuki", "Fuerza Regida"),
        (1, 11, "Macacoa 2000", "Rauw Alejandro"),
        (1, 12, "Dance With Me (feat. elkan)", "A Boogie wit da Hoodie"),
        (1, 13, "Bigger", "Burna Boy"),
        (1, 14, "COUNT UP", "Gunna"),
        (1, 15, "Let's Rock", "Kodak Black & Don Toliver"),
        (1, 16, "WAKIN UP FLEX", "Young Thug"),
        (1, 17, "IKYFL", "Tee Grizzley"),
        (1, 18, "TF?", "Don Toliver"),
        (1, 19, "Don't Chart", "Cardi B"),
        (1, 20, "GMA", "JT"),
        (1, 21, "Power Trip", "JENNIE"),
        (1, 22, "Blood In Your Eyes", "Tove Lo"),
        (1, 23, "Fast Emotion", "Zara Larsson"),
        (1, 24, "Sweet Like Candy", "Camila Cabello"),
        (1, 25, "Only One", "Fcukers"),
        (1, 26, "Sandunguea", "Arca"),
        (1, 27, "TRDWFE", "Rina Sawayama"),
        (1, 28, "All Again", "Rose Gray"),
        (1, 29, "Crazy For You", "Lana Del Rey"),
        (1, 30, "Largate", "Kali Uchis & Helado Negro"),
        (1, 31, "NO ME BUSQUES", "Omar Apollo"),
        (1, 32, "Bright Lights, Big City", "Keith Richards"),
        (1, 33, "Stone Kold Krazy Luuv", "Jesse Johnson & DāM FunK"),
        (1, 34, "Overtown Lights", "Stanley Clarke, Yussef Dayes & Robert Glasper"),
        (2, 1, "Burn This Shit Down", "Travis Scott"),
        (2, 2, "internet $tar", "Slayyyter"),
        (2, 3, "Interesting", "The Dare"),
        (2, 4, "Touch & Go", "Anitta"),
        (2, 5, "I Just Came To Pop It", "Offset"),
        (2, 6, "RCKSTRL!VING", "HXG, Tana & Quavo"),
        (2, 7, "Cookin", "21 Savage"),
        (2, 8, "Got Dat", "Pooh Shiesty"),
        (2, 9, "Don Da Da", "Young Nudy"),
        (2, 10, "CASHOUT", "SoFaygo"),
        (2, 11, "Cooties (Remix)", "Real Dimez & Sexyy Red"),
        (2, 12, "50 Bands (feat. Flo Milli)", "Latto"),
        (2, 13, "Tèt Kale Bobis", "Kodak Black & Michaël Brun"),
        (2, 14, "FLA Flow (feat. 454)", "Denzel Curry"),
        (2, 15, "You Move Me", "NEIL FRANCES"),
        (2, 16, "Don't Play Around", "CHRIS STASSY & KETTAMA"),
        (2, 17, "NIGHTMARE", "HEALTH"),
        (2, 18, "Mutual Death Warrant", "Power Trip"),
        (2, 19, "Granforma", "Overmono"),
        (2, 20, "Windsor Drop", "Overmono"),
        (2, 21, "Eighty Eight Comet", "Overmono"),
        (2, 22, "Banshee", "Overmono"),
        (2, 23, "Welcome to Leonida", "Overmono"),
    ];

    public static readonly Dictionary<uint, (string Title, string Artist)> KnownNames = new()
    {
        [0x010CD333] = ("Ras Menilik Congo (Harp)", "Augustus Pablo"),
    };

    private static readonly Dictionary<(int Disc, int Number), (string Station, string PartTitle)> FromMix = new()
    {
        [(2, 16)] = ("The Vault Radio", "Don't Play Around"),
    };

    private static readonly Dictionary<(int Disc, int Number), uint[]> BySound = BuildBySound();

    private static Dictionary<(int, int), uint[]> BuildBySound()
    {
        var menu = GameDataCatalog.MenuMusic.ToDictionary(m => m.Title, m => m.StreamIds, StringComparer.Ordinal);
        var d = new Dictionary<(int, int), uint[]>();
        foreach (var (disc, num, title, _) in Tracks)
        {
            if (menu.TryGetValue(title, out var ids)) d[(disc, num)] = ids;
        }
        return d;
    }

    [GeneratedRegex(@"[\(\[](?:feat|ft)\b[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex FeatParenRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"\s*(?:,|&|\bft\.?\s|\bfeat\.?\s|\bx\s)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex FirstArtistSplitRegex();

    [GeneratedRegex(@"\s*\((?:feat|ft)\.?\s+([^\)]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex GuestRegex();

    public static void NameKnown(IEnumerable<RadioStationDefinition> stations)
    {
        foreach (var st in stations)
        {
            foreach (var song in st.Songs)
            {
                if (KnownNames.TryGetValue(song.StreamId, out var known)
                    && (string.IsNullOrEmpty(song.Title) || song.Title.Equals("Unknown track", StringComparison.OrdinalIgnoreCase)))
                {
                    song.Title = known.Title;
                    song.Artist = known.Artist;
                }
            }
        }
    }

    private static string Plain(string text)
    {
        string noFeat = FeatParenRegex().Replace(text, " ").Replace("$", "s", StringComparison.Ordinal);
        string norm = noFeat.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(norm.Length);
        foreach (char c in norm)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && c < 128)
                sb.Append(char.ToLowerInvariant(c));
        }
        return NonAlnumRegex().Replace(sb.ToString(), string.Empty);
    }

    private static string FirstArtist(string artist) =>
        Plain(FirstArtistSplitRegex().Split(artist)[0]);

    private static (string Title, string Artist) Written(string title, string artist)
    {
        var m = GuestRegex().Match(title);
        if (!m.Success) return (title, artist);
        string cleanTitle = (title[..m.Index] + title[(m.Index + m.Length)..]).Trim();
        return (cleanTitle, $"{artist} ft. {m.Groups[1].Value}");
    }

    public static List<RadioTrackEntry> FindAlbumTracks(
        IReadOnlyList<AwcItem> scanItems,
        IReadOnlyList<RadioStationDefinition> stations)
    {
        var byPlainTitle = new Dictionary<string, List<RadioTrackEntry>>(StringComparer.Ordinal);
        var stationByName = new Dictionary<string, RadioStationDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in stations)
        {
            stationByName[st.Name] = st;
            if (st.Rules?.IsTalkRadio == true) continue;
            foreach (var song in st.Songs)
            {
                if (song.IsDjSet || string.IsNullOrWhiteSpace(song.Title)) continue;
                string key = Plain(song.Title);
                if (!byPlainTitle.TryGetValue(key, out var list)) byPlainTitle[key] = list = [];
                list.Add(song);
            }
        }

        var streamsById = new Dictionary<uint, (AwcItem Item, AwcStreamInfo Stream)>();
        foreach (var it in scanItems)
            foreach (var s in it.Streams)
                streamsById.TryAdd(s.Id, (it, s));

        var result = new List<RadioTrackEntry>();
        foreach (var (disc, number, title, artist) in Tracks)
        {
            RadioTrackEntry? entry = null;
            if (BySound.TryGetValue((disc, number), out var sids))
            {
                var found = sids.Select(id => streamsById.TryGetValue(id, out var hit) ? hit : default).ToList();
                if (found.All(x => x.Item is not null) && found.Select(x => x.Item.BaseOffset).Distinct().Count() == 1)
                {
                    var (it, s) = found[0];
                    var (wt, wa) = Written(title, artist);
                    entry = new RadioTrackEntry
                    {
                        BaseOffset = it.BaseOffset,
                        Length = it.Length ?? 0,
                        StreamIndex = s.Index,
                        StreamId = s.Id,
                        DurationSeconds = s.Seconds,
                        Headroom = s.Headroom,
                        Channels = s.Channels,
                        Title = wt,
                        Artist = wa,
                        Station = Name,
                        Category = RadioCategory.Songs,
                        Stems = found.Count > 1 ? found.Select(x => x.Stream.Index).ToList() : [],
                    };
                }
            }
            else if (FromMix.TryGetValue((disc, number), out var mixSpec))
            {
                if (stationByName.TryGetValue(mixSpec.Station, out var mixSt))
                {
                    string wantPart = Plain(mixSpec.PartTitle);
                    foreach (var mix in mixSt.Songs)
                    {
                        for (int k = 0; k < mix.Chapters.Count; k++)
                        {
                            var ch = mix.Chapters[k];
                            if (Plain(ch.Title) == wantPart)
                            {
                                double end = k + 1 < mix.Chapters.Count ? mix.Chapters[k + 1].StartSeconds : mix.DurationSeconds;
                                entry = new RadioTrackEntry
                                {
                                    BaseOffset = mix.BaseOffset,
                                    Length = mix.Length,
                                    StreamIndex = mix.StreamIndex,
                                    StreamId = mix.StreamId,
                                    DurationSeconds = Math.Round(end - ch.StartSeconds, 2),
                                    Headroom = mix.Headroom,
                                    Channels = mix.Channels,
                                    CueInSeconds = ch.StartSeconds,
                                    Cut = [ch.StartSeconds, end],
                                    Title = mixSpec.PartTitle + MixNote,
                                    Artist = string.IsNullOrWhiteSpace(ch.Artist) ? artist : ch.Artist,
                                    Station = Name,
                                    Category = RadioCategory.Songs,
                                };
                                break;
                            }
                        }
                        if (entry is not null) break;
                    }
                }
            }
            else
            {
                string first = FirstArtist(artist);
                string plainArtist = Plain(artist);
                RadioTrackEntry? match = null;
                if (byPlainTitle.TryGetValue(Plain(title), out var cands))
                {
                    match = cands
                        .Where(x => !string.IsNullOrEmpty(first) && (Plain(x.Artist).Contains(first, StringComparison.Ordinal) || plainArtist.Contains(FirstArtist(x.Artist), StringComparison.Ordinal)))
                        .OrderByDescending(x => x.DurationSeconds)
                        .FirstOrDefault();
                }
                if (match is null)
                {
                    var (wt, _) = Written(title, artist);
                    if (byPlainTitle.TryGetValue(Plain(wt), out var cands2))
                    {
                        match = cands2.FirstOrDefault(x => !string.IsNullOrEmpty(first) && Plain(x.Artist).Contains(first, StringComparison.Ordinal));
                    }
                }
                if (match is not null)
                {
                    entry = new RadioTrackEntry
                    {
                        BaseOffset = match.BaseOffset,
                        Length = match.Length,
                        StreamIndex = match.StreamIndex,
                        StreamId = match.StreamId,
                        DurationSeconds = match.DurationSeconds,
                        Headroom = match.Headroom,
                        Channels = match.Channels,
                        Title = match.Title,
                        Artist = match.Artist,
                        Station = Name,
                        Category = RadioCategory.Songs,
                    };
                }
            }

            if (entry is not null) result.Add(entry);
        }

        return result;
    }
}
