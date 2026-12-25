using Awc.Core.Games;
using Awc.Core.Storage;
using Awc.Plugin.Rage.Config;
using Awc.Plugin.Rage.Containers;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Metadata;
using Awc.Plugin.Rage.Mission;
using Awc.Plugin.Rage.Radio;
using Awc.Plugin.Rage.Rpf;
using Awc.Plugin.Rage.Score;
using Awc.Plugin.Rage.Textures;

namespace Awc.Plugin.Rage;

public sealed partial class RagePlugin
{
    string? ILogoProvider.AuxResourceLabel => "ttdb_ui.ttpf";
    IReadOnlyList<string> ILogoProvider.AuxFileExtensions { get; } = [".ttpf"];

    string? IRadioContentProvider.AuxResourceLabel => "ttdb_ui.ttpf";
    IReadOnlyList<string> IRadioContentProvider.AuxFileExtensions { get; } = [".ttpf"];

    string IRawArchiveBrowser.SourceLabel => "RPF9:";
    string IRawArchiveBrowser.IdColumnHeader => "Path hash";
    IReadOnlyList<string> IRawArchiveBrowser.FileExtensions { get; } = [".rpf"];

    public RadioIndexDocument LoadOrBuildIndex(
        string sourcePath,
        string? auxPath,
        AppPaths paths,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default,
        bool forceRebuild = false) =>
        RadioIndexBuilder.LoadOrBuild(sourcePath, auxPath, paths, onProgress, cancellationToken, forceRebuild);

    public Stream OpenTrackRawStream(string sourcePath, long baseOffset, long length)
    {
        var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Seek(Math.Max(0, baseOffset), SeekOrigin.Begin);
        return fs;
    }

    public IReadOnlyList<PackSummary> InspectPacks(
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        string sourcePath = "") =>
        AndroidPackExporter.InspectPacks(index, scoreCache, outputDirectory, sourcePath)
            .Select(d => new PackSummary(d.Id, d.Name, d.Kind, d.FileName, d.Signature, d.Status, d.ItemCount, d.EstimatedMb))
            .ToList();

    public Task<int> ExportPacksAsync(
        string sourcePath,
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        IReadOnlySet<string>? selectedIds = null,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => AndroidPackExporter.ExportAll(
            sourcePath, index, scoreCache, outputDirectory,
            AppPaths.Default, onProgress, cancellationToken, selectedIds), cancellationToken);

    public int ExtractMissingLogos(string sourceOrAuxPath, AppPaths paths, Action<string>? log = null) =>
        StationLogoCatalog.ExtractMissingLogos(sourceOrAuxPath, paths, progress: null);

    public string? ResolveLogoPath(string name, AppPaths? paths = null)
    {
        string p = StationLogoCatalog.ResolveIconPath(name, paths);
        return string.IsNullOrEmpty(p) ? null : p;
    }

    ScoreCacheDocument IInteractiveScoreProvider.LoadCached(AppPaths paths) => ScoreEngine.LoadCache(paths);

    ScoreCacheDocument IInteractiveScoreProvider.ScanArchive(
        string archivePath,
        AppPaths paths,
        Action<double, string>? onProgress,
        CancellationToken cancellationToken)
    {
        ScoreCatalogBuilder.Load(
            archivePath,
            paths,
            useCache: true,
            progress: p => onProgress?.Invoke(p, $"Scanning interactive score… {p:P0}"),
            cancellationToken);
        return ScoreEngine.LoadCache(paths);
    }

    void IInteractiveScoreProvider.ExportNamesCsv(ScoreCacheDocument cache, string outputPath) =>
        ScoreEngine.ExportNamesCsv(cache.Pieces, Path.GetFileName(cache.ArchivePath), nameStore: null, outputPath);

    MissionScanResult? IMissionFlowProvider.LoadCached(AppPaths paths) => MissionMixEngine.LoadCache(paths);

    MissionScanResult IMissionFlowProvider.ScanScripts(
        string scriptsDir,
        string? namesPath,
        ScoreCacheDocument scoreCache,
        AppPaths paths,
        Action<double, string>? onProgress,
        CancellationToken cancellationToken)
    {
        var result = MissionMixEngine.ScanScriptFolder(scriptsDir, scoreCache.Pieces, namesPath, onProgress, cancellationToken);
        MissionMixEngine.SaveCache(result, paths);
        return result;
    }

    void IMissionFlowProvider.ExportMarkdown(MissionScanResult result, string outputPath) =>
        MissionMixEngine.ExportMarkdown(result, outputPath);

    IReadOnlyList<ArchiveBrowseEntry> IRawArchiveBrowser.Scan(
        string archivePath,
        Action<double, string>? progress,
        CancellationToken cancellationToken)
    {
        var index = Rpf9Scanner.Scan(archivePath, p => progress?.Invoke(p, $"Scanning RPF9… {p:P0}"), cancellationToken);
        return index.Entries
            .Select(e => new ArchiveBrowseEntry(
                e.ArchiveIndex.ToString(),
                e.DetectedType,
                e.PathHashText,
                e.Offset,
                e.Stored,
                e.Size,
                e.TraitsText,
                e))
            .ToList();
    }

    void IRawArchiveBrowser.ExtractEntry(string archivePath, ArchiveBrowseEntry entry, string outputPath)
    {
        if (entry.NativeHandle is not RpfEntry rpfEntry)
        {
            throw new ArgumentException("Entry does not originate from this RPF9 browser.", nameof(entry));
        }

        Rpf9Scanner.ExtractMember(archivePath, rpfEntry, outputPath);
    }

    int IRawArchiveBrowser.ExtractAll(
        string archivePath,
        IEnumerable<ArchiveBrowseEntry> entries,
        string outputDir,
        Action<double, string>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(outputDir);
        var list = entries.Select(e => e.NativeHandle).OfType<RpfEntry>().ToList();
        int done = 0;
        foreach (var e in list)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = !string.IsNullOrEmpty(e.PathHashText) ? $"{e.PathHashText}.{e.DetectedType}" : $"entry_{e.Offset:X}.{e.DetectedType}";
            Rpf9Scanner.ExtractMember(archivePath, e, Path.Combine(outputDir, name), cancellationToken);
            done++;
            progress?.Invoke(done / (double)Math.Max(1, list.Count), name);
        }

        return done;
    }

    IReadOnlyList<NameImportAction> INameImportProvider.GetActions() =>
    [
        new("read_game", "Read names from game files", RequiresSourceArchive: true),
        new("openvi", "OpenVI-CE names…", "Rename streams from your local copy of OpenVI-CE/GTA6-StringsDatabase.", IsFolderPicker: true),
        new("credits", "Songs from credits page…", IsFolderPicker: false, FileExtensions: [".html", ".htm"]),
        new("import_file", "Import names…", IsFolderPicker: false, FileExtensions: [".csv", ".tsv", ".txt", ".json"]),
        new("export_csv", "Export stream names…", IsFolderPicker: false, FileExtensions: [".csv"]),
    ];

    Task<string> INameImportProvider.ExecuteActionAsync(
        string actionId,
        string? pickedPath,
        string? sourceArchivePath,
        AppPaths paths,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            var store = new NameStore(paths.TrackNamesFile);
            switch (actionId)
            {
                case "openvi" when !string.IsNullOrWhiteSpace(pickedPath):
                    int n = OpenViStrings.Import(pickedPath, paths);
                    return $"Imported {n} OpenVI-CE name(s).";
                case "credits" when !string.IsNullOrWhiteSpace(pickedPath):
                    var songs = CreditsMatcher.Parse(File.ReadAllText(pickedPath));
                    return $"Parsed {songs.Count} song(s) from credits HTML.";
                case "import_file" when !string.IsNullOrWhiteSpace(pickedPath):
                    var (imported, skipped) = store.ImportFile(pickedPath, []);
                    return $"Imported {imported} track name(s) ({skipped} skipped).";
                case "read_game" when !string.IsNullOrWhiteSpace(sourceArchivePath):
                    var scan = AwcScanner.ScanContainerCached(sourceArchivePath, null, cancellationToken, useCache: true);
                    var wanted = scan.Items.SelectMany(i => i.Streams).Select(s => s.Id).ToHashSet();
                    var (names, stations) = GameConfigReader.ReadNames(sourceArchivePath, wanted);
                    if (stations.Count > 0) NameStore.SaveStations(stations);
                    return $"Read {names.Count} name(s) and {stations.Count} station(s).";
                default:
                    return string.Empty;
            }
        }, cancellationToken);
    }
}
