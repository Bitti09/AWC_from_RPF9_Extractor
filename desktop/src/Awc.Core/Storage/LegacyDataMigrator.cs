using System.Text.Json;

namespace Awc.Core.Storage;

/// <summary>
/// Non-destructive first-run migrator. Copies data from the previous .NET folder
/// (&lt;AppData&gt;/AWC-Tool-next) when present, otherwise converts legacy Python settings, names,
/// caches, and logos from &lt;AppData&gt;/AWC-Tool into &lt;AppData&gt;/GameAudioSuite.
/// Never deletes source folders.
/// </summary>
public static class LegacyDataMigrator
{
    public static MigrationRecordDto? RunIfNeeded(AppPaths? paths = null, bool force = false)
    {
        paths ??= AppPaths.Default;
        paths.EnsureDirectories();

        if (!force && File.Exists(paths.MigrationMarkerFile))
        {
            return null;
        }

        // 1. Prefer copying existing .NET data from AWC-Tool-next -> GameAudioSuite.
        bool hasPreviousNext = !string.IsNullOrWhiteSpace(paths.PreviousNextRoot)
                               && Directory.Exists(paths.PreviousNextRoot)
                               && !string.Equals(
                                   Path.GetFullPath(paths.PreviousNextRoot).TrimEnd(Path.DirectorySeparatorChar),
                                   Path.GetFullPath(paths.NextRoot).TrimEnd(Path.DirectorySeparatorChar),
                                   StringComparison.OrdinalIgnoreCase);

        if (hasPreviousNext)
        {
            var migratedFromNext = new List<string>();
            CopyDirectoryRecursive(paths.PreviousNextRoot, paths.NextRoot, skipFiles: ["migration.json"], migratedFromNext);
            var recordFromNext = new MigrationRecordDto
            {
                SourceDirectory = paths.PreviousNextRoot,
                MigratedItems = migratedFromNext,
            };
            NextJson.Save(paths.MigrationMarkerFile, recordFromNext);
            return recordFromNext;
        }

        // 2. Fallback: migrate legacy Python AWC-Tool data.
        if (!Directory.Exists(paths.LegacyRoot))
        {
            var emptyRecord = new MigrationRecordDto
            {
                SourceDirectory = paths.LegacyRoot,
                MigratedItems = [],
            };
            NextJson.Save(paths.MigrationMarkerFile, emptyRecord);
            return emptyRecord;
        }

        var migrated = new List<string>();

        MigrateToolSettings(paths, migrated);
        MigrateRadioSettings(paths, migrated);
        MigrateSimpleDictionaryFile(Path.Combine(paths.LegacyRoot, "advert_names.json"), paths.AdvertNamesFile,
            dict => new AdvertNamesDto { Adverts = dict }, "advert_names.json", migrated);
        MigrateGroupNames(paths, migrated);
        CopyRawJsonIfPresent(Path.Combine(paths.LegacyRoot, "track_names.json"), paths.TrackNamesFile, "track_names.json", migrated);
        CopyRawJsonIfPresent(Path.Combine(paths.LegacyRoot, "score.json"), paths.ScoreCacheFile, "score.json", migrated);
        CopyRawJsonIfPresent(Path.Combine(paths.LegacyRoot, "missions.json"), paths.MissionsCacheFile, "missions.json", migrated);
        CopyRawJsonIfPresent(Path.Combine(paths.LegacyRoot, "radio_index.json"), paths.RadioIndexCacheFile, "radio_index.json", migrated);
        CopyRawJsonIfPresent(Path.Combine(paths.LegacyRoot, "radio_credits.json"), paths.CreditsCacheFile, "radio_credits.json", migrated);
        MigrateCacheDirectory(paths, migrated);
        MigrateIconsDirectory(paths, migrated);

        var record = new MigrationRecordDto
        {
            SourceDirectory = paths.LegacyRoot,
            MigratedItems = migrated,
        };
        NextJson.Save(paths.MigrationMarkerFile, record);
        return record;
    }

    private static void MigrateToolSettings(AppPaths paths, List<string> migrated)
    {
        string legacyFile = Path.Combine(paths.LegacyRoot, "settings.json");
        if (!File.Exists(legacyFile))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(legacyFile));
            var root = doc.RootElement;
            var dto = new ToolSettingsDto();
            if (root.TryGetProperty("lang", out var lang) && lang.ValueKind == JsonValueKind.String)
            {
                dto.Language = lang.GetString() ?? "en";
            }
            if (root.TryGetProperty("theme", out var theme) && theme.ValueKind == JsonValueKind.String)
            {
                dto.Theme = theme.GetString() ?? "Dark";
            }
            if (root.TryGetProperty("outdir", out var outdir) && outdir.ValueKind == JsonValueKind.String)
            {
                dto.LastOutputDir = outdir.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("cache", out var cache) && cache.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                dto.UseScanCache = cache.GetBoolean();
            }

            NextJson.Save(paths.ToolSettingsFile, dto);
            migrated.Add("settings.json -> tool-settings.json");
        }
        catch
        {
            // Ignore malformed legacy settings
        }
    }

    private static void MigrateRadioSettings(AppPaths paths, List<string> migrated)
    {
        string legacyFile = Path.Combine(paths.LegacyRoot, "radio.json");
        if (!File.Exists(legacyFile))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(legacyFile));
            var root = doc.RootElement;
            var dto = new RadioSettingsDto();

            if (root.TryGetProperty("rpf", out var rpf) && rpf.ValueKind == JsonValueKind.String)
                dto.RpfPath = rpf.GetString() ?? string.Empty;
            if (root.TryGetProperty("pool", out var pool) && pool.ValueKind == JsonValueKind.String)
                dto.TtpfPath = pool.GetString() ?? string.Empty;
            if (root.TryGetProperty("ttpf", out var ttpf) && ttpf.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(dto.TtpfPath))
                dto.TtpfPath = ttpf.GetString() ?? string.Empty;
            if (root.TryGetProperty("lang", out var lang) && lang.ValueKind == JsonValueKind.String)
                dto.Language = lang.GetString() ?? "en";
            // Python radio.json keys (radio/awc_radio.py): "crossfade", "last_station", "vol", "dj", "content",
            // "podcast_memory". "fade" is accepted as a legacy alias for "crossfade".
            if (root.TryGetProperty("crossfade", out var fade) && fade.TryGetDouble(out double fadeVal))
                dto.CrossfadeSeconds = Math.Clamp(fadeVal, 0.0, 12.0);
            else if (root.TryGetProperty("fade", out var oldFade) && oldFade.TryGetDouble(out double oldFadeVal))
                dto.CrossfadeSeconds = Math.Clamp(oldFadeVal, 0.0, 12.0);
            if (root.TryGetProperty("dj", out var dj) && dj.ValueKind is JsonValueKind.True or JsonValueKind.False)
                dto.DjOverSongs = dj.GetBoolean();
            if (root.TryGetProperty("last_station", out var st) && st.ValueKind == JsonValueKind.String)
                dto.LastStation = st.GetString() ?? string.Empty;
            if (root.TryGetProperty("vol", out var vol) && vol.TryGetDouble(out double v))
                dto.Volume = v > 1.0 ? Math.Clamp(v / 100.0, 0.0, 1.0) : Math.Clamp(v, 0.0, 1.0);

            // CONTENT = ("ads", "news", "dj", "talk", "jingles"); the fallback is the older single "ads" switch.
            if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                var set = content.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString() ?? string.Empty)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                dto.ContentAdverts = set.Contains("ads");
                dto.ContentNews = set.Contains("news");
                dto.ContentDjTalk = set.Contains("dj");
                dto.ContentTalkShows = set.Contains("talk");
                dto.ContentJingles = set.Contains("jingles");
            }
            else if (root.TryGetProperty("ads", out var oldAds) && oldAds.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                // Older settings: one "ads" switch (legacy content_set(bool)).
                dto.ContentAdverts = oldAds.GetBoolean();
            }

            // Python awc_radio_podcasts.py: cfg["podcast_memory"] = {"heard": {key: [sec, done]}, "last": {...}}
            if (root.TryGetProperty("podcast_memory", out var pods) && pods.ValueKind == JsonValueKind.Object
                && pods.TryGetProperty("heard", out var heard) && heard.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in heard.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() >= 1
                        && prop.Value[0].TryGetDouble(out double sec))
                    {
                        dto.PodcastPositions[prop.Name] = sec;
                    }
                    else if (prop.Value.TryGetDouble(out double direct))
                    {
                        dto.PodcastPositions[prop.Name] = direct;
                    }
                }
            }
            else if (root.TryGetProperty("podcasts", out var oldPods) && oldPods.ValueKind == JsonValueKind.Object)
            {
                // Older settings: plain {key: seconds} under "podcasts".
                foreach (var prop in oldPods.EnumerateObject())
                {
                    if (prop.Value.TryGetDouble(out double sec))
                    {
                        dto.PodcastPositions[prop.Name] = sec;
                    }
                }
            }

            NextJson.Save(paths.RadioSettingsFile, dto);
            migrated.Add("radio.json -> radio-settings.json");
        }
        catch
        {
            // Ignore malformed legacy radio settings
        }
    }

    private static void MigrateGroupNames(AppPaths paths, List<string> migrated)
    {
        string legacyFile = Path.Combine(paths.LegacyRoot, "group_names.json");
        if (!File.Exists(legacyFile))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(legacyFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

            var groups = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var archiveProp in doc.RootElement.EnumerateObject())
            {
                if (archiveProp.Value.ValueKind != JsonValueKind.Object) continue;
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in archiveProp.Value.EnumerateObject())
                {
                    // Skip metadata keys like "~auto": [5, 6, 8, ...] which are arrays, not strings
                    if (entry.Value.ValueKind == JsonValueKind.String)
                    {
                        string val = entry.Value.GetString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(val))
                        {
                            map[entry.Name] = val;
                        }
                    }
                }
                if (map.Count > 0)
                {
                    groups[archiveProp.Name] = map;
                }
            }

            NextJson.Save(paths.GroupNamesFile, new GroupNamesDto { Groups = groups });
            migrated.Add($"group_names.json ({groups.Count} archive(s))");
        }
        catch
        {
            // Ignore malformed legacy group names
        }
    }

    private static void MigrateSimpleDictionaryFile<T>(
        string legacyFile,
        string destFile,
        Func<Dictionary<string, string>, T> wrap,
        string label,
        List<string> migrated)
    {
        if (!File.Exists(legacyFile))
        {
            return;
        }

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(legacyFile));
            if (raw is not null)
            {
                NextJson.Save(destFile, wrap(raw));
                migrated.Add(label);
            }
        }
        catch
        {
            // Ignore
        }
    }

    private static void CopyRawJsonIfPresent(string src, string dst, string label, List<string> migrated)
    {
        if (!File.Exists(src))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dst))!);
            File.Copy(src, dst, overwrite: true);
            migrated.Add(label);
        }
        catch
        {
            // Ignore
        }
    }

    private static void MigrateCacheDirectory(AppPaths paths, List<string> migrated)
    {
        string legacyCache = Path.Combine(paths.LegacyRoot, "cache");
        if (!Directory.Exists(legacyCache))
        {
            return;
        }

        int scanCount = 0;
        int rpfCount = 0;
        foreach (string file in Directory.EnumerateFiles(legacyCache))
        {
            string name = Path.GetFileName(file);
            try
            {
                if (name.EndsWith(".rpf.json.gz", StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(file, Path.Combine(paths.RpfCacheDir, name), overwrite: true);
                    rpfCount++;
                }
                else if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(file, Path.Combine(paths.ScansCacheDir, name), overwrite: true);
                    scanCount++;
                }
            }
            catch
            {
                // Ignore locked/unreadable files
            }
        }

        if (scanCount > 0) migrated.Add($"cache/*.json ({scanCount} files)");
        if (rpfCount > 0) migrated.Add($"cache/*.rpf.json.gz ({rpfCount} files)");
    }

    private static void MigrateIconsDirectory(AppPaths paths, List<string> migrated)
    {
        string legacyIcons = Path.Combine(paths.LegacyRoot, "icons");
        if (!Directory.Exists(legacyIcons))
        {
            return;
        }

        int count = 0;
        foreach (string file in Directory.EnumerateFiles(legacyIcons, "*.png"))
        {
            try
            {
                File.Copy(file, Path.Combine(paths.IconsDir, Path.GetFileName(file)), overwrite: true);
                count++;
            }
            catch
            {
                // Ignore
            }
        }

        if (count > 0)
        {
            migrated.Add($"icons/*.png ({count} logos)");
        }
    }

    private static void CopyDirectoryRecursive(
        string sourceDir,
        string destDir,
        IReadOnlyCollection<string> skipFiles,
        List<string> migrated)
    {
        int fileCount = 0;
        foreach (string srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDir, srcFile);
            string fileName = Path.GetFileName(srcFile);
            if (skipFiles.Any(s => string.Equals(s, fileName, StringComparison.OrdinalIgnoreCase))
                && string.Equals(Path.GetDirectoryName(relative), string.Empty, StringComparison.Ordinal))
            {
                continue;
            }

            string dstFile = Path.Combine(destDir, relative);
            try
            {
                if (File.Exists(dstFile))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                File.Copy(srcFile, dstFile, overwrite: false);
                fileCount++;
            }
            catch
            {
                // Ignore locked or unreadable files
            }
        }

        if (fileCount > 0)
        {
            migrated.Add($"previous AppData ({fileCount} files)");
        }
    }
}
