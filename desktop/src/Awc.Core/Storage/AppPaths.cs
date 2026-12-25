using System.Text.Json;
using System.Text.Json.Serialization;

namespace Awc.Core.Storage;

/// <summary>
/// Cross-platform paths for the suite (&lt;AppData&gt;/GameAudioSuite), the previous .NET folder
/// (&lt;AppData&gt;/AWC-Tool-next), and the legacy Python folder (&lt;AppData&gt;/AWC-Tool).
/// </summary>
public sealed class AppPaths
{
    public const string DefaultFolderName = "GameAudioSuite";
    public const string PreviousNextFolderName = "AWC-Tool-next";
    public const string LegacyFolderName = "AWC-Tool";

    public string NextRoot { get; }
    public string PreviousNextRoot { get; }
    public string LegacyRoot { get; }

    public string PluginsDir => Path.Combine(NextRoot, "plugins");
    public string ForPlugin(string gameId) => Path.Combine(PluginsDir, SanitizePluginKey(gameId));

    public string ToolSettingsFile => Path.Combine(NextRoot, "tool-settings.json");
    public string RadioSettingsFile => Path.Combine(NextRoot, "radio-settings.json");
    public string MigrationMarkerFile => Path.Combine(NextRoot, "migration.json");

    public string NamesDir => Path.Combine(NextRoot, "names");
    public string TrackNamesFile => Path.Combine(NamesDir, "tracks.json");
    public string StationsFile => Path.Combine(NamesDir, "stations.json");
    public string GroupNamesFile => Path.Combine(NamesDir, "groups.json");
    public string AdvertNamesFile => Path.Combine(NamesDir, "adverts.json");
    public string OpenViNamesFile => Path.Combine(NamesDir, "openvi-ce.json");

    public string CacheDir => Path.Combine(NextRoot, "cache");
    public string ScansCacheDir => Path.Combine(CacheDir, "scans");
    public string RpfCacheDir => Path.Combine(CacheDir, "rpf");
    public string ScoreCacheFile => Path.Combine(CacheDir, "score.json");
    public string MissionsCacheFile => Path.Combine(CacheDir, "missions.json");
    public string RadioIndexCacheFile => Path.Combine(CacheDir, "radio-index.json");
    public string CreditsCacheFile => Path.Combine(CacheDir, "credits.json");

    public string IconsDir => Path.Combine(NextRoot, "icons");
    public string LogsDir => Path.Combine(NextRoot, "logs");

    public static AppPaths Default { get; } = CreateDefault();

    public AppPaths(string nextRoot, string legacyRoot, string? previousNextRoot = null)
    {
        NextRoot = nextRoot;
        LegacyRoot = legacyRoot;
        PreviousNextRoot = previousNextRoot ?? string.Empty;
    }

    public static AppPaths CreateDefault()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return new AppPaths(
            Path.Combine(appData, DefaultFolderName),
            Path.Combine(appData, LegacyFolderName),
            Path.Combine(appData, PreviousNextFolderName));
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(NextRoot);
        Directory.CreateDirectory(PluginsDir);
        Directory.CreateDirectory(NamesDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(ScansCacheDir);
        Directory.CreateDirectory(RpfCacheDir);
        Directory.CreateDirectory(IconsDir);
        Directory.CreateDirectory(LogsDir);
    }

    private static string SanitizePluginKey(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return "default";
        var chars = gameId.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')
            .ToArray();
        string cleaned = new string(chars).Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "default" : cleaned;
    }
}

public static class NextJson
{
    public const int CurrentSchemaVersion = 1;

    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static T LoadOrDefault<T>(string path, Func<T> factory)
    {
        if (!File.Exists(path))
        {
            return factory();
        }

        try
        {
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, Options) ?? factory();
        }
        catch
        {
            return factory();
        }
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class ToolSettingsDto
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string LastGameId { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "Dark";
    public bool UseScanCache { get; set; } = true;
    public bool GroupByStation { get; set; } = true;
    public bool SplitMixesAtMarkers { get; set; }
    public double MinDurationSeconds { get; set; }
    public string LastOutputDir { get; set; } = string.Empty;
    public string LastArchivePath { get; set; } = string.Empty;
    public List<string> LastScanPaths { get; set; } = [];
    public string LastScriptsDir { get; set; } = string.Empty;
    public string LastNamesPath { get; set; } = string.Empty;
    public string AudioDeviceName { get; set; } = string.Empty;
    public double Volume { get; set; } = 0.8;
    public bool WriteM3u8 { get; set; } = true;
    public string SelectedExportFormat { get; set; } = "Opus (lossless)";
    public bool VerboseLogging { get; set; } = true;
    public string ScoreArchivePath { get; set; } = string.Empty;
    public double ScoreMinSeconds { get; set; } = 30.0;

    /// <summary>
    /// Interactive-score playback: use SparkIV's flat -6 dB per stem instead of the stems' own mix levels from
    /// the music chunk (the clip's AWC headroom is applied either way).
    /// </summary>
    public bool ScoreFlatHeadroom { get; set; } = true;

    /// <summary>Apply the AWC headroom (0x48/0x76 centibels) on playback and export (plan section 4).</summary>
    public bool ApplyHeadroom { get; set; } = true;

    /// <summary>Write chapter markers (FFMETADATA for FLAC/Opus/MP3, cue chunks for WAV).</summary>
    public bool ExportChapters { get; set; } = true;

    /// <summary>Embed the station logo as cover art (FLAC/MP3 picture, Opus METADATA_BLOCK_PICTURE).</summary>
    public bool ExportCoverArt { get; set; } = true;

    /// <summary>Write the 0x76 loop points as a WAV smpl chunk / LOOPSTART-LOOPLENGTH tags.</summary>
    public bool ExportLoopChunks { get; set; } = true;

    /// <summary>Write REPLAYGAIN_* tags from the container's headroom and peak fields.</summary>
    public bool ExportReplayGain { get; set; } = true;

    /// <summary>Write an *.awc.json sidecar next to every export with the parsed fields.</summary>
    public bool ExportJsonSidecar { get; set; }

    /// <summary>SoundFlow playback speed (1.0 = normal, pitch-preserved WSOLA stretch).</summary>
    public double PlaybackSpeed { get; set; } = 1.0;

    /// <summary>Stereo balance (0 = left, 0.5 = center, 1 = right).</summary>
    public double Pan { get; set; } = 0.5;

    /// <summary>Whether the ten-band EQ is active.</summary>
    public bool EqEnabled { get; set; }

    /// <summary>EQ band gains in dB for the ten center frequencies (NativeAudioHost.EqFrequencies).</summary>
    public List<double> EqGains { get; set; } = [];

    /// <summary>Gentle "night mode" compressor on the playback chain.</summary>
    public bool NightModeCompressor { get; set; }
}

public sealed class RadioSettingsDto
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string LastGameId { get; set; } = string.Empty;
    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "Dark";
    public string RpfPath { get; set; } = string.Empty;
    public string TtpfPath { get; set; } = string.Empty;
    public double CrossfadeSeconds { get; set; } = 3.0;
    public bool DjOverSongs { get; set; }
    public bool ContentAdverts { get; set; }
    public bool ContentNews { get; set; }
    public bool ContentDjTalk { get; set; } = true;
    public bool ContentTalkShows { get; set; }
    public bool ContentJingles { get; set; } = true;
    public string LastStation { get; set; } = string.Empty;
    public int LastTabIndex { get; set; }
    public bool ShuffleEnabled { get; set; }
    public bool RepeatEnabled { get; set; }
    public string RepeatMode { get; set; } = "off"; // "off" | "all" | "one"
    public bool ApplyHeadroom { get; set; } = true;
    public string AudioDeviceName { get; set; } = string.Empty;
    public double Volume { get; set; } = 0.8;
    public string PackOutputFolder { get; set; } = string.Empty;
    public bool VerboseLogging { get; set; } = true;
    public string TimeDisplayMode { get; set; } = "elapsed";
    public string OnDemandSortField { get; set; } = "Artist";
    public bool OnDemandSortDescending { get; set; }
    public bool CompactStationList { get; set; }
    public Dictionary<string, double> PodcastPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>SoundFlow playback speed (1.0 = normal, pitch-preserved WSOLA stretch).</summary>
    public double PlaybackSpeed { get; set; } = 1.0;

    /// <summary>Stereo balance (0 = left, 0.5 = center, 1 = right).</summary>
    public double Pan { get; set; } = 0.5;

    /// <summary>Whether the ten-band EQ is active.</summary>
    public bool EqEnabled { get; set; }

    /// <summary>EQ band gains in dB for the ten center frequencies (NativeAudioHost.EqFrequencies).</summary>
    public List<double> EqGains { get; set; } = [];

    /// <summary>Gentle "night mode" compressor on the playback chain.</summary>
    public bool NightModeCompressor { get; set; }
    public HashSet<string> PodcastHeard { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PodcastLastEpisode { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class MigrationRecordDto
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public DateTimeOffset MigratedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string SourceDirectory { get; set; } = string.Empty;
    public List<string> MigratedItems { get; set; } = [];
}

public sealed class AdvertNamesDto
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public Dictionary<string, string> Adverts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class GroupNamesDto
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public Dictionary<string, Dictionary<string, string>> Groups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
