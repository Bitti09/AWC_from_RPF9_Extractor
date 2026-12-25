using Awc.Audio;
using Awc.Core.Games;
using Awc.Core.Storage;
using Awc.Plugin.Lotus.Compression;

namespace Awc.Plugin.Lotus;

/// <summary>Build-time plugin for Warframe / Soulframe Cache.Windows archives (lotus-lib C# port).</summary>
public sealed class LotusPlugin : IGamePlugin, IGameAudioPlugin, IPluginSettingsProvider
{
    public const string Id = "lotus";
    private const string SettingOodlePath = "oodle_path";
    private const string SettingIncludeDeleted = "include_deleted";

    public string GameId => Id;
    public string DisplayName => "Warframe / Soulframe (Lotus Cache)";
    public GameCapabilities Capabilities =>
        GameCapabilities.DirectorySource
        | GameCapabilities.ResurrectDeleted;
    public GameSourceKind SourceKind => GameSourceKind.Both;
    public string SourceLabel => "Cache.Windows / H.*.toc";
    public IReadOnlyList<string> FileExtensions { get; } = [".toc"];
    public IReadOnlyList<string> GroupingModes { get; } = ["Folder"];
    public IReadOnlyList<string> CreditsLines { get; } =
    [
        "Lotus cache reader ported from Bitti09/lotus-lib (ymelois/lotus-lib, MIT), originally based on Puxtril/LotusLib (C++). LZ4 via K4os.Compression.LZ4 (MIT). Oodle library is user-provided and never bundled.",
    ];

    public bool CanOpen(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Directory.Exists(path))
        {
            return Directory.EnumerateFiles(path, "H.*.toc").Any();
        }

        string name = Path.GetFileName(path);
        return name.StartsWith("H.", StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".toc", StringComparison.OrdinalIgnoreCase);
    }

    public IGameDataArchive Open(string path)
    {
        var settings = LotusSettings.Load(AppPaths.Default);
        OodleNative.ConfiguredPath = string.IsNullOrWhiteSpace(settings.OodleLibraryPath) ? null : settings.OodleLibraryPath;
        return new LotusArchive(path, settings.IncludeDeletedEntries);
    }

    public IAwcOpusPacketSource? OpenOpusPackets(IGameDataArchive archive, IAudioEntryHandle handle, bool applyHeadroom = true) =>
        archive is LotusArchive lotus ? lotus.OpenOpusPackets(handle) : null;

    public IReadOnlyList<PluginSettingDescriptor> GetSettings() =>
    [
        new(SettingOodlePath, "Oodle library path", "file",
            "Optional path to user-provided liboo2corelinux64.so / oo2core_*_win64.dll for post-ensmallening Oodle blocks.",
            [".so", ".dll", ".dylib"]),
        new(SettingIncludeDeleted, "Include deleted / replaced cache entries", "bool",
            "Shows timestamp==0 entries with a .deleted suffix when reading Lotus TOC files."),
    ];

    public object? GetSettingValue(string key, AppPaths paths)
    {
        var dto = LotusSettings.Load(paths);
        return key switch
        {
            SettingOodlePath => dto.OodleLibraryPath,
            SettingIncludeDeleted => dto.IncludeDeletedEntries,
            _ => null,
        };
    }

    public void SetSettingValue(string key, object? value, AppPaths paths)
    {
        var dto = LotusSettings.Load(paths);
        switch (key)
        {
            case SettingOodlePath:
                dto.OodleLibraryPath = value as string ?? string.Empty;
                break;
            case SettingIncludeDeleted:
                dto.IncludeDeletedEntries = value is true;
                break;
        }
        LotusSettings.Save(paths, dto);
    }
}
