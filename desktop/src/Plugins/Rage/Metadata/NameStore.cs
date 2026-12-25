using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Awc.Plugin.Rage.Hashing;
using Awc.Core.Storage;

namespace Awc.Plugin.Rage.Metadata;

public sealed class TrackRecord
{
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("artist")] public string Artist { get; set; } = string.Empty;
    [JsonPropertyName("station")] public string Station { get; set; } = string.Empty;

    public string Label =>
        !string.IsNullOrEmpty(Artist) && !string.IsNullOrEmpty(Title)
            ? $"{Artist} \u2013 {Title}"
            : (!string.IsNullOrEmpty(Title) ? Title : Artist);
}

/// <summary>
/// Persists user-known and resolved track names in %APPDATA%\AWC-Tool\track_names.json
/// and station names in stations.json (100% compatible with the Python apps).
/// </summary>
public sealed partial class NameStore
{
    private const string BadFilenameChars = "<>:\"/\\|?*";

    [GeneratedRegex(@"^(?:0x)?([0-9A-Fa-f]{8})$")]
    private static partial Regex Hex8Regex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"core\.radiostation\.([^/\\]+?)\.rpf", RegexOptions.IgnoreCase)]
    private static partial Regex BankStationRegex();

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private sealed class TracksFileDoc
    {
        [JsonPropertyName("tracks")] public Dictionary<string, TrackRecord>? Tracks { get; set; }
    }

    private sealed class StationsFileDoc
    {
        [JsonPropertyName("stations")] public List<string>? Stations { get; set; }
    }

    public string FilePath { get; }
    public Dictionary<string, TrackRecord> Tracks { get; } = new(StringComparer.OrdinalIgnoreCase);

    public NameStore(string? path = null)
    {
        FilePath = path ?? DefaultPath();
        Load();
    }

    public static string AppDataDirectory => AppPaths.Default.NamesDir;

    public static string DefaultPath()
    {
        string next = AppPaths.Default.TrackNamesFile;
        if (File.Exists(next)) return next;
        string legacy = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AWC-Tool",
            "track_names.json");
        return File.Exists(legacy) ? legacy : next;
    }

    public static string StationsPath()
    {
        string next = AppPaths.Default.StationsFile;
        if (File.Exists(next)) return next;
        string legacy = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AWC-Tool",
            "stations.json");
        return File.Exists(legacy) ? legacy : next;
    }

    public static string Key(uint sid) => $"{sid:X8}";

    public static string NormalizedName(string text) =>
        NonAlnumRegex().Replace(text.ToLowerInvariant(), "_").Trim('_');

    public static uint? ParseId(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Hex8Regex().Match(text.Trim());
        return m.Success && uint.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)
            ? v
            : null;
    }

    public static string SafeFilename(string? s, string fallback = "track")
    {
        if (string.IsNullOrEmpty(s)) return fallback;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            sb.Append(BadFilenameChars.Contains(c) || c < 32 ? '_' : c);
        }

        string cleaned = sb.ToString().Trim(' ', '.');
        if (cleaned.Length > 120) cleaned = cleaned[..120];
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    public static (string Artist, string Title) SplitArtistTitle(string text)
    {
        foreach (string sep in new[] { " - ", " \u2013 ", " \u2014 " })
        {
            int idx = text.IndexOf(sep, StringComparison.Ordinal);
            if (idx >= 0)
            {
                return (text[..idx].Trim(), text[(idx + sep.Length)..].Trim());
            }
        }
        return (string.Empty, text.Trim());
    }

    public static List<string> LoadStations()
    {
        try
        {
            var doc = JsonSerializer.Deserialize<StationsFileDoc>(File.ReadAllText(StationsPath(), Encoding.UTF8));
            return (doc?.Stations ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static void SaveStations(IEnumerable<string> stations)
    {
        try
        {
            Directory.CreateDirectory(AppDataDirectory);
            var doc = new StationsFileDoc
            {
                Stations = stations.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList(),
            };
            File.WriteAllText(StationsPath(), JsonSerializer.Serialize(doc, WriteOptions), Encoding.UTF8);
        }
        catch
        {
            // Non-fatal.
        }
    }

    public void Load()
    {
        Tracks.Clear();
        try
        {
            if (!File.Exists(FilePath)) return;
            var doc = JsonSerializer.Deserialize<TracksFileDoc>(File.ReadAllText(FilePath, Encoding.UTF8));
            if (doc?.Tracks is null) return;
            foreach (var (k, v) in doc.Tracks)
            {
                if (Hex8Regex().IsMatch(k) && v is not null)
                {
                    Tracks[k.ToUpperInvariant()] = new TrackRecord
                    {
                        Title = v.Title?.Trim() ?? string.Empty,
                        Artist = v.Artist?.Trim() ?? string.Empty,
                        Station = v.Station?.Trim() ?? string.Empty,
                    };
                }
            }
        }
        catch
        {
            Tracks.Clear();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
            var sorted = Tracks.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new TracksFileDoc { Tracks = sorted }, WriteOptions), Encoding.UTF8);
        }
        catch
        {
            // Non-fatal.
        }
    }

    public TrackRecord? Get(uint sid)
    {
        if (Tracks.TryGetValue(Key(sid), out var r)) return r;
        if (Tracks.TryGetValue(Key(sid & Joaat.StreamIdMask), out var r2)) return r2;
        return null;
    }

    public void Set(uint sid, string title = "", string artist = "", string station = "")
    {
        string t = title.Trim();
        string a = artist.Trim();
        string s = station.Trim();
        string k = Key(sid);
        if (!string.IsNullOrEmpty(t) || !string.IsNullOrEmpty(a))
        {
            Tracks[k] = new TrackRecord { Title = t, Artist = a, Station = s };
        }
        else
        {
            Tracks.Remove(k);
        }
    }

    public (int Matched, int Skipped) ImportFile(string path, IEnumerable<uint> knownIds)
    {
        var known = new Dictionary<uint, uint>();
        foreach (uint i in knownIds)
        {
            known.TryAdd(i & Joaat.StreamIdMask, i);
        }

        byte[] raw = File.ReadAllBytes(path);
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(raw);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.Latin1.GetString(raw);
        }

        var entries = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || text.TrimStart().StartsWith('{')
            ? ParseJsonEntries(text)
            : ParseTextEntries(text);

        int matched = 0, skipped = 0;
        foreach (var (sidRaw, nameKey, rec) in entries)
        {
            uint? sid = sidRaw;
            if (sid.HasValue && known.Count > 0 && sid.Value <= Joaat.StreamIdMask && known.TryGetValue(sid.Value, out uint full))
            {
                sid = full;
            }
            else if (!sid.HasValue && !string.IsNullOrEmpty(nameKey))
            {
                string baseName = Path.GetFileNameWithoutExtension(nameKey);
                foreach (string cand in new[] { nameKey, nameKey.Replace(' ', '_'), baseName, NormalizedName(nameKey), NormalizedName(baseName) })
                {
                    uint h = Joaat.Hash(cand) & Joaat.StreamIdMask;
                    if (known.TryGetValue(h, out uint found))
                    {
                        sid = found;
                        break;
                    }
                }
            }

            if (!sid.HasValue || (string.IsNullOrEmpty(rec.Title) && string.IsNullOrEmpty(rec.Artist)))
            {
                skipped++;
                continue;
            }

            string k = Key(sid.Value);
            var prev = Get(sid.Value);
            if (prev is not null && !string.IsNullOrEmpty(prev.Artist) && string.IsNullOrEmpty(rec.Artist))
            {
                if (!string.IsNullOrEmpty(rec.Station) && string.IsNullOrEmpty(prev.Station))
                {
                    prev.Station = rec.Station;
                }
                skipped++;
                continue;
            }

            Tracks[k] = rec;
            matched++;
        }

        if (matched > 0)
        {
            Save();
        }

        return (matched, skipped);
    }

    public static Dictionary<string, string> MakeTags(TrackRecord? rec, string station = "", int number = 0)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(rec?.Title)) tags["TITLE"] = rec.Title;
        if (!string.IsNullOrEmpty(rec?.Artist)) tags["ARTIST"] = rec.Artist;
        string album = !string.IsNullOrEmpty(rec?.Station) ? rec.Station : station;
        if (!string.IsNullOrEmpty(album)) tags["ALBUM"] = album;
        if (number > 0) tags["TRACKNUMBER"] = number.ToString(CultureInfo.InvariantCulture);
        return tags;
    }

    public static string? WriteM3u8(string folder, IReadOnlyList<(string FileName, double Seconds, string Label)> entries, string name = "playlist.m3u8")
    {
        if (entries.Count == 0) return null;
        string path = Path.Combine(folder, name);
        var sb = new StringBuilder();
        sb.Append("#EXTM3U\r\n");
        foreach (var (fn, sec, label) in entries)
        {
            string title = !string.IsNullOrEmpty(label) ? label : Path.GetFileNameWithoutExtension(fn);
            sb.Append($"#EXTINF:{(int)Math.Round(sec)},{title}\r\n{fn}\r\n");
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>
    /// Writes a round-trip editable semicolon-delimited CSV template matching Python <c>NameStore.write_template</c>.
    /// </summary>
    public void WriteTemplate(string path, IEnumerable<(uint Id, string AwcName, string GroupName)> streams)
    {
        var sb = new StringBuilder();
        sb.Append("id;title;artist;station;awc;group\r\n");
        var seen = new HashSet<uint>();
        foreach (var (id, awcName, groupName) in streams)
        {
            if (!seen.Add(id)) continue;
            var rec = Get(id);
            sb.Append(CsvEscape(Key(id), ';')).Append(';')
              .Append(CsvEscape(rec?.Title ?? string.Empty, ';')).Append(';')
              .Append(CsvEscape(rec?.Artist ?? string.Empty, ';')).Append(';')
              .Append(CsvEscape(rec?.Station ?? string.Empty, ';')).Append(';')
              .Append(CsvEscape(awcName, ';')).Append(';')
              .Append(CsvEscape(groupName, ';')).Append("\r\n");
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string CsvEscape(string val, char delim)
    {
        if (val.Contains(delim) || val.Contains('"') || val.Contains('\n') || val.Contains('\r'))
            return "\"" + val.Replace("\"", "\"\"") + "\"";
        return val;
    }

    private static string[] SplitCsvLine(string line, char delim)
    {
        var cells = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        cur.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cur.Append(c);
                }
            }
            else if (c == '"' && cur.Length == 0)
            {
                inQuotes = true;
            }
            else if (c == delim)
            {
                cells.Add(cur.ToString());
                cur.Clear();
            }
            else
            {
                cur.Append(c);
            }
        }
        cells.Add(cur.ToString());
        return cells.ToArray();
    }

    private static List<(uint? Sid, string? NameKey, TrackRecord Rec)> ParseJsonEntries(string text)
    {
        var result = new List<(uint?, string?, TrackRecord)>();
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Object)
        {
            root = tracksEl;
        }
        if (root.ValueKind != JsonValueKind.Object) return result;

        foreach (var prop in root.EnumerateObject())
        {
            TrackRecord rec;
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var (a, t) = SplitArtistTitle(prop.Value.GetString() ?? string.Empty);
                rec = new TrackRecord { Title = t, Artist = a };
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                string title = GetStr(prop.Value, "title") is { Length: > 0 } t ? t : GetStr(prop.Value, "name");
                rec = new TrackRecord
                {
                    Title = title,
                    Artist = GetStr(prop.Value, "artist"),
                    Station = GetStr(prop.Value, "station"),
                };
            }
            else
            {
                continue;
            }

            uint? sid = ParseId(prop.Name);
            result.Add((sid, sid.HasValue ? null : prop.Name, rec));
        }

        return result;
    }

    private static string GetStr(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString()?.Trim() ?? string.Empty) : string.Empty;

    private static List<(uint? Sid, string? NameKey, TrackRecord Rec)> ParseTextEntries(string text)
    {
        var lines = text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'))
            .ToList();
        if (lines.Count == 0) return [];

        string first = lines[0];
        char delim = new[] { ',', ';', '\t', '|' }.MaxBy(c => first.Count(ch => ch == c));
        var head = SplitCsvLine(first, delim).Select(h => h.Trim().Trim('"').ToLowerInvariant()).ToArray();
        var knownHeaders = new HashSet<string> { "id", "hash", "name", "key", "title", "artist", "station", "album", "text", "bank" };
        var result = new List<(uint?, string?, TrackRecord)>();

        if (first.Contains(delim) && head.Count(h => knownHeaders.Contains(h)) >= 2)
        {
            var col = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < head.Length; i++) col.TryAdd(head[i], i);

            string Cell(string[] row, params string[] keys)
            {
                foreach (string k in keys)
                {
                    if (col.TryGetValue(k, out int i) && i < row.Length)
                    {
                        return row[i].Trim().Trim('"');
                    }
                }
                return string.Empty;
            }

            foreach (string line in lines.Skip(1))
            {
                var row = SplitCsvLine(line, delim);
                uint? sid = ParseId(Cell(row, "id", "hash"));
                string rawText = Cell(row, "text");
                string rawBank = Cell(row, "bank");
                string key = Cell(row, "name", "key");
                if (string.IsNullOrEmpty(key)) key = rawText;

                string title = Cell(row, "title");
                string artist = Cell(row, "artist");
                if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist) && !string.IsNullOrEmpty(key))
                {
                    if (!string.IsNullOrEmpty(rawText) && rawText.Contains('_') && !rawText.Contains(" - ", StringComparison.Ordinal))
                    {
                        title = PrettySlug(rawText);
                    }
                    else
                    {
                        (artist, title) = SplitArtistTitle(key);
                    }
                }

                if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist) && !string.IsNullOrEmpty(rawBank) && !rawBank.Contains('/') && !rawBank.Contains('\\'))
                {
                    title = rawBank;
                    if (string.IsNullOrEmpty(key)) key = rawBank;
                }

                string station = Cell(row, "station", "album");
                if (string.IsNullOrEmpty(station) && !string.IsNullOrEmpty(rawBank))
                {
                    var m = BankStationRegex().Match(rawBank);
                    if (m.Success) station = PrettySlug(m.Groups[1].Value);
                }

                result.Add((sid, string.IsNullOrEmpty(key) ? null : key, new TrackRecord { Title = title, Artist = artist, Station = station }));
            }
        }
        else
        {
            foreach (string line in lines)
            {
                var (a, t) = SplitArtistTitle(line.Trim());
                result.Add((null, line.Trim(), new TrackRecord { Title = t, Artist = a }));
            }
        }

        return result;
    }

    private static string PrettySlug(string s)
    {
        var upper = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "fm", "dj", "tv", "vc" };
        var words = s.Split(['_', ' '], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Select(w => upper.Contains(w) ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
    }
}
