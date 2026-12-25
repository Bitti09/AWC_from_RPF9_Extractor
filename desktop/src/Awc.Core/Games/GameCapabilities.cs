namespace Awc.Core.Games;

/// <summary>
/// Optional feature flags declared by a game plugin. Base UI apps (`Awc.Tool.App` and
/// `Awc.Radio.App`) keep all rich tabs/panels in the host and activate each surface only when
/// the active plugin sets the matching flag and implements its companion interface.
/// </summary>
[Flags]
public enum GameCapabilities
{
    None = 0,
    DirectorySource = 1 << 0,
    InteractiveScore = 1 << 1,
    MissionFlow = 1 << 2,
    RawArchiveBrowser = 1 << 3,
    LiveRadio = 1 << 4,
    PackExport = 1 << 5,
    LogoExtraction = 1 << 6,
    NameImport = 1 << 7,
    CustomSidecar = 1 << 8,
    AuxResourceFile = 1 << 9,
    ResurrectDeleted = 1 << 10,
}

/// <summary>What kind of filesystem path a game plugin opens as its primary source.</summary>
public enum GameSourceKind
{
    File,
    Directory,
    Both,
}

/// <summary>Neutral RGBA8888 decoded image (logos, covers, textures) used by UI helpers.</summary>
public sealed record DecodedImage(int Width, int Height, byte[] RgbaPixels);

/// <summary>Optional container-level layout parameters needed to wrap compressed PCM/ADPCM/xWMA.</summary>
public readonly record struct AudioStreamFormat(
    short BitsPerSample = 0,
    ushort BlockAlign = 0,
    ushort SamplesPerBlock = 0,
    uint AverageBytesPerSecond = 0);

/// <summary>One plugin-supplied row in the neutral info drawer.</summary>
public sealed record AudioInfoRow(string Group, string Label, string Value);

/// <summary>Neutral row for the optional raw-archive browser tab.</summary>
public sealed record ArchiveBrowseEntry(
    string ArchiveLabel,
    string DetectedType,
    string IdHex,
    long Offset,
    long StoredSize,
    long Size,
    string Traits,
    object? NativeHandle = null);

/// <summary>Describes one plugin-contributed action in the Names menu.</summary>
public sealed record NameImportAction(
    string Id,
    string Label,
    string? ToolTip = null,
    bool IsFolderPicker = false,
    IReadOnlyList<string>? FileExtensions = null,
    bool RequiresSourceArchive = false,
    bool IsSavePicker = false);

/// <summary>Describes one plugin-owned setting surfaced in the neutral Settings window.</summary>
public sealed record PluginSettingDescriptor(
    string Key,
    string Label,
    string Kind,
    string? Description = null,
    IReadOnlyList<string>? FileExtensions = null);

/// <summary>Plugin capability for the optional Raw Archive Contents tab.</summary>
public interface IRawArchiveBrowser
{
    string SourceLabel { get; }
    string IdColumnHeader { get; }
    IReadOnlyList<string> FileExtensions { get; }
    IReadOnlyList<ArchiveBrowseEntry> Scan(string archivePath, Action<double, string>? progress = null, CancellationToken cancellationToken = default);
    void ExtractEntry(string archivePath, ArchiveBrowseEntry entry, string outputPath);
    int ExtractAll(string archivePath, IEnumerable<ArchiveBrowseEntry> entries, string outputDir, Action<double, string>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>Plugin capability for extracting and resolving game logos/covers.</summary>
public interface ILogoProvider
{
    string? AuxResourceLabel { get; }
    IReadOnlyList<string> AuxFileExtensions { get; }
    int ExtractMissingLogos(string sourceOrAuxPath, Storage.AppPaths paths, Action<string>? log = null);
    string? ResolveLogoPath(string name, Storage.AppPaths? paths = null);
}

/// <summary>Plugin capability for reading/importing game-specific track names and credits.</summary>
public interface INameImportProvider
{
    IReadOnlyList<NameImportAction> GetActions();
    Task<string> ExecuteActionAsync(string actionId, string? pickedPath, string? sourceArchivePath, Storage.AppPaths paths, CancellationToken cancellationToken = default);
}

/// <summary>Plugin capability for writing game-specific export metadata sidecars.</summary>
public interface IExportMetadataProvider
{
    string SidecarExtension { get; }
    void WriteSidecar(string audioPath, IGameDataArchive archive, IAudioEntryHandle handle, IReadOnlyDictionary<string, string>? extraTags = null);
}

/// <summary>Plugin capability feeding the base Radio engine and Radio app.</summary>
public interface IRadioContentProvider
{
    string? AuxResourceLabel { get; }
    IReadOnlyList<string> AuxFileExtensions { get; }
    RadioIndexDocument LoadOrBuildIndex(
        string sourcePath,
        string? auxPath,
        Storage.AppPaths paths,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default,
        bool forceRebuild = false,
        Func<Storage.AppPaths, RadioIndexDocument>? loadExisting = null);
}

/// <summary>Describes one pack produced by <see cref="IPackExportProvider"/>.</summary>
public sealed record PackSummary(
    string Id,
    string Name,
    string Kind,
    string FileName,
    string Signature,
    string Status,
    int ItemCount,
    double EstimatedMb);

/// <summary>Plugin capability for exporting portable audio packs (e.g. Android AWCPACK1).</summary>
public interface IPackExportProvider
{
    IReadOnlyList<PackSummary> InspectPacks(
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        string sourcePath = "");
    Task<int> ExportPacksAsync(
        string sourcePath,
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        IReadOnlySet<string>? selectedIds = null,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default,
        Storage.AppPaths? paths = null);
}

/// <summary>Plugin capability for the Interactive Score &amp; Branches tab.</summary>
public interface IInteractiveScoreProvider
{
    ScoreCacheDocument LoadCached(Storage.AppPaths paths);
    ScoreCacheDocument ScanArchive(string archivePath, Storage.AppPaths paths, Action<double, string>? onProgress = null, CancellationToken cancellationToken = default);
    void ExportNamesCsv(ScoreCacheDocument cache, string outputPath);
}

/// <summary>Plugin capability for the Mission Mixes &amp; Branch Builder tab.</summary>
public interface IMissionFlowProvider
{
    string SilenceToken => "_SILENCE_";
    MissionScanResult? LoadCached(Storage.AppPaths paths);
    MissionScanResult ScanScripts(string scriptsDir, string? namesPath, ScoreCacheDocument scoreCache, Storage.AppPaths paths, Action<double, string>? onProgress = null, CancellationToken cancellationToken = default);
    void ExportMarkdown(MissionScanResult result, string outputPath);
    IReadOnlyList<BranchPreset> BranchesForSubgroup(string subgroup, IReadOnlyList<ScorePiece> pieces, MissionScanResult? cache) => [];
    IReadOnlyList<BranchPreset> SuggestBranches(IReadOnlyList<ScorePiece> pieces) => [];
}

/// <summary>Plugin capability exposing typed settings fields to the neutral Settings dialog.</summary>
public interface IPluginSettingsProvider
{
    IReadOnlyList<PluginSettingDescriptor> GetSettings();
    object? GetSettingValue(string key, Storage.AppPaths paths);
    void SetSettingValue(string key, object? value, Storage.AppPaths paths);
}
