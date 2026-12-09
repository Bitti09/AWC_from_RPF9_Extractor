using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Awc.Core.Hashing;

namespace Awc.Core.Metadata;

public sealed record CreditsSong(string Station, string Section, string Title, string Artist);

/// <summary>
/// Parses and matches songs from the publisher's public credits page against AWC stream IDs and game config names.
/// </summary>
public static partial class CreditsMatcher
{
    public const string DefaultUrl = "https://www.rockstargames.com/VI/credits";

    private static readonly HashSet<string> UpperWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "fm", "dj", "tv", "vc", "usa", "uk", "us",
    };

    private static readonly HashSet<string> NotRadio = new(StringComparer.OrdinalIgnoreCase)
    {
        "main score", "additional score", "supplemental score", "additional music",
        "tv shows", "tv media", "video games", "podcasts", "tv news",
        "rusty anchor cover band", "radio idents & imaging", "radio ads",
        "clearance", "a very special thanks",
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["htwoo"] = "h2o",
        ["sixfourfive"] = "645",
        ["threehundredblackout"] = "300blackout",
        ["beethovensymphonyseven"] = "symphonyno7inamajorop92iiallegretto",
        ["getmoneyanthem"] = "gma",
        ["goshorty"] = "50bands",
        ["walkingintherain"] = "chiataytrongmua",
    };

    [GeneratedRegex(@"<(h[1-6]|q|p)\b[^>]*>(.*?)</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\(.*?\)|\[.*?\]")]
    private static partial Regex ParensRegex();

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex AlnumWordRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\s+(?:ft\.?|feat\.?|featuring|with|x)\s+|\s*[,&/]\s*|\s+and\s+", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistSplitRegex();

    public static bool IsRadio(string station) => !NotRadio.Contains(station);

    public static async Task<string> DownloadAsync(string url = DefaultUrl, CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 AWC-Tool");
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        return await http.GetStringAsync(url, cancellationToken);
    }

    public static string PrettyStation(string name)
    {
        static string PrettyWord(string w)
        {
            string low = w.ToLowerInvariant();
            if (UpperWords.Contains(low) || w.Any(char.IsDigit) || !low.Any(c => "aeiouy".Contains(c)))
            {
                return w.ToUpperInvariant();
            }
            return char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant();
        }

        return string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => string.Join('-', w.Split('-').Select(PrettyWord))));
    }

    public static List<CreditsSong> Parse(string htmlText)
    {
        int start = htmlText.IndexOf("MAIN SCORE", StringComparison.Ordinal);
        if (start < 0) start = 0;
        string slice = htmlText[Math.Max(0, start - 4000)..];

        var songs = new List<CreditsSong>();
        string? station = null;
        string? section = null;
        int curIndex = -1;

        foreach (Match m in TokenRegex().Matches(slice))
        {
            string tag = m.Groups[1].Value.ToLowerInvariant();
            string text = WebUtility.HtmlDecode(HtmlTagRegex().Replace(m.Groups[2].Value, string.Empty)).Trim();

            if (tag == "h2" && songs.Count > 0)
            {
                break;
            }
            if (tag == "h3")
            {
                station = text;
                section = null;
                curIndex = -1;
            }
            else if (tag == "h4")
            {
                section = text;
                curIndex = -1;
            }
            else if (tag == "q" && station is not null && !string.IsNullOrEmpty(text))
            {
                songs.Add(new CreditsSong(PrettyStation(station), section ?? string.Empty, text, string.Empty));
                curIndex = songs.Count - 1;
            }
            else if (tag == "p" && curIndex >= 0 && string.IsNullOrEmpty(songs[curIndex].Artist))
            {
                songs[curIndex] = songs[curIndex] with { Artist = text };
            }
        }

        return songs;
    }

    public static string DisplayTitle(string title) => WhitespaceRegex().Replace(title, " ").Trim();

    public static string Fold(string text)
    {
        var replaced = text
            .Replace("ł", "l").Replace("Ł", "L")
            .Replace("ø", "o").Replace("Ø", "O")
            .Replace("đ", "d").Replace("Đ", "D")
            .Replace("ß", "ss")
            .Replace("æ", "ae").Replace("Æ", "AE")
            .Replace("œ", "oe");

        string norm = replaced.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(norm.Length);
        foreach (char c in norm)
        {
            if (c < 128 && c != '\'')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    public static string Compact(string text) =>
        string.Concat(AlnumWordRegex().Matches(Fold(text)).Select(m => m.Value));

    public static List<string> Candidates(string title)
    {
        string plain = ParensRegex().Replace(title, " ");
        var result = new List<string>(2);
        foreach (string t in new[] { plain, title })
        {
            string w = string.Join('_', AlnumWordRegex().Matches(Fold(t)).Select(m => m.Value));
            if (!string.IsNullOrEmpty(w) && !result.Contains(w, StringComparer.Ordinal))
            {
                result.Add(w);
            }
        }
        return result;
    }

    public static Dictionary<uint, (string Title, string Artist, string Station)> Match(
        IEnumerable<CreditsSong> songs,
        IEnumerable<uint> wantedIds)
    {
        var wanted = new HashSet<uint>(wantedIds);
        var found = new Dictionary<uint, (string, string, string)>();
        foreach (var s in songs)
        {
            foreach (string cand in Candidates(s.Title))
            {
                uint sid = Joaat.Hash(cand) & Joaat.StreamIdMask;
                if (wanted.Contains(sid))
                {
                    found.TryAdd(sid, (DisplayTitle(s.Title), s.Artist, s.Station));
                }
            }
        }
        return found;
    }

    public static (string Title, string Artist)? Lookup(
        IReadOnlyList<CreditsSong> songs,
        string station,
        string title,
        IEnumerable<string>? artists = null,
        bool ownOnly = false)
    {
        string want = Compact(title.Replace('_', ' '));
        if (string.IsNullOrEmpty(want)) return null;

        var who = (artists ?? [])
            .Select(x => Compact(x.Replace('_', ' ')))
            .Where(a => a.Length >= 3 && a != "special")
            .ToList();

        var wants = new HashSet<string>(StringComparer.Ordinal) { want };
        if (Aliases.TryGetValue(want, out string? alias)) wants.Add(alias);
        foreach (string a in who)
        {
            if (want.StartsWith(a, StringComparison.Ordinal) && want.Length > a.Length)
            {
                wants.Add(want[a.Length..]);
            }
        }

        CreditsSong? best = null;
        double bestRank = 0.0;

        foreach (var s in songs)
        {
            bool own = string.Equals(s.Station, station, StringComparison.Ordinal);
            if (ownOnly && !own) continue;

            bool radio = IsRadio(s.Station);
            string full = Compact(s.Title);
            string plain = Compact(ParensRegex().Replace(s.Title, " "));
            string artistC = Compact(s.Artist);
            bool sameArtist = who.Any(a => artistC.Contains(a, StringComparison.Ordinal));
            if (!radio && !sameArtist) continue;

            double rank;
            if (wants.Contains(full) || wants.Contains(plain))
            {
                if (who.Count > 0 && !sameArtist && !own) continue;
                rank = 3.0 + (wants.Contains(full) ? 0.1 : 0.0);
            }
            else if (sameArtist && !string.IsNullOrEmpty(plain) &&
                     (plain.StartsWith(want, StringComparison.Ordinal) || want.StartsWith(plain, StringComparison.Ordinal) || full.StartsWith(want, StringComparison.Ordinal)))
            {
                rank = 2.0;
            }
            else if (sameArtist && SequenceSimilarity(want, full) >= 0.8)
            {
                rank = 1.0;
            }
            else
            {
                continue;
            }

            if (own) rank += 1.0;
            if (sameArtist) rank += 0.6;
            if (radio) rank += 0.2;
            if (who.Count > 0 && artistC.Contains(who[0], StringComparison.Ordinal)) rank += 0.3;

            if (rank > bestRank)
            {
                best = s;
                bestRank = rank;
            }
        }

        return best is not null ? (DisplayTitle(best.Title), best.Artist) : null;
    }

    public static Dictionary<string, string> ArtistNames(IEnumerable<CreditsSong> songs)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in songs)
        {
            foreach (string part in ArtistSplitRegex().Split(s.Artist))
            {
                string key = Compact(part);
                if (!string.IsNullOrEmpty(key))
                {
                    result.TryAdd(key, part.Trim());
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Computes Ratcliff/Obershelp similarity ratio (0..1), equivalent to Python's difflib.SequenceMatcher.ratio().
    /// </summary>
    public static double SequenceSimilarity(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0) return 1.0;
        if (a.Length == 0 || b.Length == 0) return 0.0;
        int matches = CountMatchingChars(a.AsSpan(), b.AsSpan());
        return 2.0 * matches / (a.Length + b.Length);
    }

    private static int CountMatchingChars(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.IsEmpty || b.IsEmpty) return 0;

        int bestLen = 0, bestI = 0, bestJ = 0;
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];

        for (int i = 0; i < a.Length; i++)
        {
            for (int j = 0; j < b.Length; j++)
            {
                if (a[i] == b[j])
                {
                    int len = prev[j] + 1;
                    curr[j + 1] = len;
                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestI = i - len + 1;
                        bestJ = j - len + 1;
                    }
                }
                else
                {
                    curr[j + 1] = 0;
                }
            }
            (prev, curr) = (curr, prev);
        }

        if (bestLen == 0) return 0;
        return bestLen
            + CountMatchingChars(a[..bestI], b[..bestJ])
            + CountMatchingChars(a[(bestI + bestLen)..], b[(bestJ + bestLen)..]);
    }
}
