using Awc.Core.Storage;
using Awc.Plugin.Lotus.Compression;

namespace Awc.Plugin.Lotus;

public sealed class LotusSettingsDto
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string OodleLibraryPath { get; set; } = string.Empty;
    public bool IncludeDeletedEntries { get; set; }
}

public static class LotusSettings
{
    public static string SettingsPath(AppPaths paths) => Path.Combine(paths.ForPlugin(LotusPlugin.Id), "settings.json");

    public static LotusSettingsDto Load(AppPaths paths) =>
        NextJson.LoadOrDefault(SettingsPath(paths), () => new LotusSettingsDto());

    public static void Save(AppPaths paths, LotusSettingsDto dto)
    {
        Directory.CreateDirectory(paths.ForPlugin(LotusPlugin.Id));
        NextJson.Save(SettingsPath(paths), dto);
        OodleNative.ConfiguredPath = string.IsNullOrWhiteSpace(dto.OodleLibraryPath) ? null : dto.OodleLibraryPath;
    }
}
