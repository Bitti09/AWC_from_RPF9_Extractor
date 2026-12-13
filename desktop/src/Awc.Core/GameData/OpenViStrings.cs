using System.Text;
using System.Text.Json;
using Awc.Core.Hashing;
using Awc.Core.Storage;

namespace Awc.Core.GameData;

/// <summary>
/// Optional stream names from OpenVI-CE's GTA6-StringsDatabase (file names of the game's archives).
/// The database is © 2026 OpenVI-CE, all rights reserved; this tool does not ship or mirror it. The user points
/// at their own copy of <c>GTA6/ArchiveItems/audio.txt</c>; its <c>.awc</c> names are hashed to the 32-bit sound
/// ids so streams the game config does not name get a title. Credit: OpenVI-CE (GTA6-StringsDatabase).
/// </summary>
public static class OpenViStrings
{
    public const string SourceUrl = "https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase";
    public const string Credit = "OpenVI-CE (GTA6-StringsDatabase)";
    public const string Notice =
        "GTA6-StringsDatabase, Copyright (c) 2026 OpenVI-CE. All rights reserved. " +
        "Source: https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase. " +
        "Any use must credit OpenVI-CE (GTA6-StringsDatabase) and link to the source; keep the OpenVI-CE header.";

    private static readonly Dictionary<uint, string> ByHash = [];
    private static readonly Dictionary<uint, string> ByMasked = [];

    public static int Count => ByHash.Count;

    public static void Load(AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        ByHash.Clear();
        ByMasked.Clear();
        if (!File.Exists(paths.OpenViNamesFile)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(paths.OpenViNamesFile));
            if (!doc.RootElement.TryGetProperty("names", out var names) || names.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var p in names.EnumerateObject())
            {
                if (!uint.TryParse(p.Name, System.Globalization.NumberStyles.HexNumber, null, out uint h)) continue;
                string? value = p.Value.GetString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                ByHash[h] = value;
                ByMasked[h & Joaat.StreamIdMask] = value;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            ByHash.Clear();
            ByMasked.Clear();
        }
    }

    /// <summary>Reads the user's <c>audio.txt</c> (a file, the ArchiveItems folder, or the repository root).</summary>
    /// <returns>The number of imported names; 0 when no audio.txt was found.</returns>
    public static int Import(string path, AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        string? audio = FindAudioTxt(path);
        if (audio is null) return 0;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in File.ReadLines(audio, Encoding.UTF8))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            string stem = line.EndsWith(".awc", StringComparison.OrdinalIgnoreCase) ? line[..^4] : line;
            if (stem.Length == 0) continue;

            Add(map, stem, stem);
            Add(map, line, stem);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(paths.OpenViNamesFile)!);
        NextJson.Save(paths.OpenViNamesFile, new OpenViNameCache
        {
            Source = SourceUrl,
            Credit = Credit,
            Notice = Notice,
            Count = map.Count,
            Names = map,
        });
        Load(paths);
        return map.Count;
    }

    public static string? Resolve(uint streamId)
    {
        if (ByHash.TryGetValue(streamId, out var name)) return name;
        return ByMasked.TryGetValue(streamId & Joaat.StreamIdMask, out var masked) ? masked : null;
    }

    private static void Add(Dictionary<string, string> map, string name, string display)
    {
        // the game's stream ids are 32-bit joaat of the sound name; the archive name usually carries ".awc"
        map[$"{Joaat.Hash(name):X8}"] = display;
        map[$"{Joaat.Hash(name) & Joaat.StreamIdMask:X8}"] = display;
    }

    private static string? FindAudioTxt(string path)
    {
        if (File.Exists(path))
        {
            return Path.GetFileName(path).Equals("audio.txt", StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        if (!Directory.Exists(path)) return null;
        string direct = Path.Combine(path, "audio.txt");
        if (File.Exists(direct)) return direct;
        string archiveItems = Path.Combine(path, "GTA6", "ArchiveItems", "audio.txt");
        if (File.Exists(archiveItems)) return archiveItems;
        // one level down: the user picked the database's GTA6 folder or similar
        foreach (string candidate in Directory.EnumerateFiles(path, "audio.txt", SearchOption.AllDirectories).Take(8))
        {
            if (candidate.Contains("ArchiveItems", StringComparison.OrdinalIgnoreCase)) return candidate;
        }

        return null;
    }

    public sealed class OpenViNameCache
    {
        public int SchemaVersion { get; set; } = 1;
        public string Source { get; set; } = string.Empty;
        public string Credit { get; set; } = string.Empty;
        public string Notice { get; set; } = string.Empty;
        public int Count { get; set; }
        public Dictionary<string, string> Names { get; set; } = [];
    }
}
