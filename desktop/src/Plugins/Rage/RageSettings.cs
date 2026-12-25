using Awc.Core.Storage;

namespace Awc.Plugin.Rage;

/// <summary>RAGE-specific plugin settings and cache paths under <c>plugins/rage/</c>.</summary>
public sealed class RageSettingsDto
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string RpfPath { get; set; } = string.Empty;
    public string TtpfPath { get; set; } = string.Empty;
    public string ScoreArchivePath { get; set; } = string.Empty;
    public double ScoreMinSeconds { get; set; } = 30.0;
    public bool ScoreFlatHeadroom { get; set; } = true;
    public bool GroupByStation { get; set; } = true;
    public string LastStation { get; set; } = string.Empty;
}

public sealed class RagePaths
{
    public string Root { get; }
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string RpfCacheDir => Path.Combine(Root, "rpf");
    public string ScoreCacheFile => Path.Combine(Root, "score.json");
    public string MissionsCacheFile => Path.Combine(Root, "missions.json");
    public string StationsFile => Path.Combine(Root, "stations.json");

    public RagePaths(AppPaths appPaths)
    {
        Root = appPaths.ForPlugin("rage");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(RpfCacheDir);
    }

    public RageSettingsDto LoadSettings(AppPaths? fallback = null)
    {
        if (File.Exists(SettingsFile))
        {
            return NextJson.LoadOrDefault(SettingsFile, () => new RageSettingsDto());
        }

        // One-time fallback to legacy fields in Tool/Radio settings DTOs.
        var dto = new RageSettingsDto();
        if (fallback is not null)
        {
            var tool = NextJson.LoadOrDefault(fallback.ToolSettingsFile, () => new ToolSettingsDto());
            var radio = NextJson.LoadOrDefault(fallback.RadioSettingsFile, () => new RadioSettingsDto());
            dto.RpfPath = !string.IsNullOrWhiteSpace(radio.RpfPath) ? radio.RpfPath : tool.LastArchivePath;
            dto.TtpfPath = radio.TtpfPath;
            dto.ScoreArchivePath = tool.ScoreArchivePath;
            dto.ScoreMinSeconds = tool.ScoreMinSeconds;
            dto.ScoreFlatHeadroom = tool.ScoreFlatHeadroom;
            dto.GroupByStation = tool.GroupByStation;
            dto.LastStation = radio.LastStation;
        }

        return dto;
    }

    public void SaveSettings(RageSettingsDto settings)
    {
        EnsureDirectories();
        NextJson.Save(SettingsFile, settings);
    }
}
