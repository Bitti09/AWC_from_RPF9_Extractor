using Awc.Audio;
using Awc.Core.Games;
using Awc.Core.Storage;
using SoundFlow.Interfaces;
using Awc.Plugin.Rage.Audio;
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
        bool forceRebuild = false,
        Func<AppPaths, RadioIndexDocument>? loadExisting = null) =>
        RadioIndexBuilder.LoadOrBuild(sourcePath, auxPath, paths, onProgress, cancellationToken, forceRebuild, loadExisting);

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
        CancellationToken cancellationToken = default,
        AppPaths? paths = null) =>
        Task.Run(() => AndroidPackExporter.ExportAll(
            sourcePath, index, scoreCache, outputDirectory,
            paths ?? AppPaths.Default, onProgress, cancellationToken, selectedIds), cancellationToken);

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

    string IMissionFlowProvider.SilenceToken => MissionMixEngine.SilenceToken;

    IReadOnlyList<BranchPreset> IMissionFlowProvider.BranchesForSubgroup(
        string subgroup,
        IReadOnlyList<ScorePiece> pieces,
        MissionScanResult? cache) =>
        MissionMixEngine.BranchesForSubgroup(subgroup, pieces, cache);

    IReadOnlyList<BranchPreset> IMissionFlowProvider.SuggestBranches(IReadOnlyList<ScorePiece> pieces) =>
        MissionMixEngine.SuggestBranches(pieces);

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

    string IExportMetadataProvider.SidecarExtension => ".awc.json";

    void IExportMetadataProvider.WriteSidecar(
        string audioPath,
        IGameDataArchive archive,
        IAudioEntryHandle handle,
        IReadOnlyDictionary<string, string>? extraTags)
    {
        if (archive is not RageArchive rage || rage.TryGetContainer(handle) is not { } target)
        {
            return;
        }

        RageExportMetadata.WriteSidecar(
            audioPath + ".awc.json",
            target.Awc,
            target.Bank,
            target.Index,
            extraTags ?? new Dictionary<string, string>(),
            Path.GetFileName(audioPath));
    }

    IReadOnlyList<NameImportAction> INameImportProvider.GetActions() =>
    [
        new("read_game", "Read names from game files", RequiresSourceArchive: true),
        new("openvi", "OpenVI-CE names…", "Rename streams from your local copy of OpenVI-CE/GTA6-StringsDatabase.", IsFolderPicker: true),
        new("credits", "Songs from credits page…", IsFolderPicker: false, FileExtensions: [".html", ".htm"]),
        new("import_file", "Import names…", IsFolderPicker: false, FileExtensions: [".csv", ".tsv", ".txt", ".json"]),
        new("export_csv", "Export stream names…", IsFolderPicker: false, FileExtensions: [".csv"], IsSavePicker: true),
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
                    if (!string.IsNullOrWhiteSpace(sourceArchivePath) && File.Exists(sourceArchivePath))
                    {
                        var creditScan = AwcScanner.ScanContainerCached(sourceArchivePath, null, cancellationToken, useCache: true);
                        var wantedIds = creditScan.Items.SelectMany(i => i.Streams).Select(s => s.Id).ToHashSet();
                        var matched = CreditsMatcher.Match(songs, wantedIds);
                        var stationsFound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (sid, info) in matched)
                        {
                            store.Set(sid, info.Title, info.Artist, info.Station);
                            if (!string.IsNullOrWhiteSpace(info.Station)) stationsFound.Add(info.Station);
                        }
                        if (matched.Count > 0) store.Save();
                        if (stationsFound.Count > 0) NameStore.SaveStations(stationsFound);
                        return $"Parsed {songs.Count} song(s); matched & saved {matched.Count} stream(s).";
                    }
                    return $"Parsed {songs.Count} song(s) from credits HTML (open archive first to match stream IDs).";
                case "import_file" when !string.IsNullOrWhiteSpace(pickedPath):
                    var (imported, skipped) = store.ImportFile(pickedPath, []);
                    return $"Imported {imported} track name(s) ({skipped} skipped).";
                case "read_game" when !string.IsNullOrWhiteSpace(sourceArchivePath):
                    var scan = AwcScanner.ScanContainerCached(sourceArchivePath, null, cancellationToken, useCache: true);
                    var wanted = scan.Items.SelectMany(i => i.Streams).Select(s => s.Id).ToHashSet();
                    var (names, stations) = GameConfigReader.ReadNames(sourceArchivePath, wanted);
                    int savedNames = 0;
                    foreach (var (sid, rawName) in names)
                    {
                        if (store.Get(sid) is null)
                        {
                            store.Set(sid, GameConfigReader.PrettySlug(rawName), string.Empty, string.Empty);
                            savedNames++;
                        }
                    }
                    if (savedNames > 0) store.Save();
                    if (stations.Count > 0) NameStore.SaveStations(stations);
                    return $"Read {names.Count} name(s) ({savedNames} new saved) and {stations.Count} station(s).";
                case "export_csv" when !string.IsNullOrWhiteSpace(pickedPath):
                    var lines = new List<string> { "stream_id,title,artist,station" };
                    foreach (var (key, rec) in store.Tracks.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        lines.Add($"{key},\"{rec.Title.Replace("\"", "\"\"")}\",\"{rec.Artist.Replace("\"", "\"\"")}\",\"{rec.Station.Replace("\"", "\"\"")}\"");
                    }
                    File.WriteAllLines(pickedPath, lines);
                    return $"Exported {store.Tracks.Count} name(s) to {Path.GetFileName(pickedPath)}.";
                default:
                    return string.Empty;
            }
        }, cancellationToken);
    }

    (ISoundDataProvider Provider, short Headroom) IRadioAudioProvider.CreateTrackProvider(
        string sourcePath,
        RadioTrackEntry track,
        bool applyHeadroom)
    {
        if (track.Parts.Count > 1)
        {
            var segs = new List<BranchSegment>(track.Parts.Count);
            short firstHr = 0;
            for (int i = 0; i < track.Parts.Count; i++)
            {
                var pt = track.Parts[i];
                var awc = new AwcFile(sourcePath, pt.BaseOffset, null);
                if (i == 0 && pt.StreamIndex < awc.Streams.Count) firstHr = awc.Streams[pt.StreamIndex].Headroom;
                var pkt = new MusicOpusPacketSource(awc, pt.StreamIndex, applyHeadroom: applyHeadroom);
                segs.Add(new BranchSegment($"Part {i + 1}", new AwcOpusDataProvider(pkt, ownsSource: true), ownsProvider: true));
            }

            return (new SequentialBranchDataProvider(segs), firstHr);
        }

        long? sliceLen = track.Length > 0 ? track.Length : null;
        var mainAwc = new AwcFile(sourcePath, track.BaseOffset, sliceLen);
        short hr = track.StreamIndex < mainAwc.Streams.Count ? mainAwc.Streams[track.StreamIndex].Headroom : (short)0;

        if (track.Stems.Count > 1)
        {
            var stemChannels = new List<StemChannel>(track.Stems.Count);
            for (int idx = 0; idx < track.Stems.Count; idx++)
            {
                var pkt = new MusicOpusPacketSource(mainAwc, track.Stems[idx], applyHeadroom: applyHeadroom);
                stemChannels.Add(new StemChannel($"Layer {idx + 1}", new AwcOpusDataProvider(pkt, ownsSource: true)));
            }

            return (new MultiStemDataProvider(stemChannels), hr);
        }

        var mainPkt = new MusicOpusPacketSource(mainAwc, track.StreamIndex, applyHeadroom: applyHeadroom);
        return (new AwcOpusDataProvider(mainPkt, ownsSource: true), hr);
    }

    short IRadioAudioProvider.ReadTrackHeadroom(string sourcePath, RadioTrackEntry track)
    {
        long? len = track.Length > 0 ? track.Length : null;
        var awc = new AwcFile(sourcePath, track.BaseOffset, len);
        return track.StreamIndex < awc.Streams.Count ? awc.Streams[track.StreamIndex].Headroom : (short)0;
    }

    ISoundDataProvider? IRadioAudioProvider.CreateBedProvider(string sourcePath, RadioTrackEntry bed, bool applyHeadroom)
    {
        long? bedLen = bed.Length > 0 ? bed.Length : null;
        var bedAwc = new AwcFile(sourcePath, bed.BaseOffset, bedLen);
        var bedPkt = new MusicOpusPacketSource(bedAwc, bed.StreamIndex, applyHeadroom: applyHeadroom);
        return new AwcOpusDataProvider(bedPkt, ownsSource: true);
    }

    ISoundDataProvider? IRadioAudioProvider.CreateSpeechProvider(string sourcePath, DjSpeechClip clip, bool applyHeadroom)
    {
        var spPkt = new SpeechClipOpusPacketSource(sourcePath, clip.BankOffset, clip.StreamIndex, applyHeadroom: applyHeadroom);
        return new AwcOpusDataProvider(spPkt, ownsSource: true);
    }

    private sealed record RageScoreAutomation(
        IReadOnlyDictionary<uint, List<ScoreGainCurve>>? Curves,
        IReadOnlyDictionary<uint, List<ScoreFilterMod>>? Filters);

    object? IScoreLiveAudioProvider.LoadAutomation(string archivePath)
    {
        try
        {
            var cfg = new ScoreCatalogBuilder.Config(archivePath);
            var curves = ScoreCatalogBuilder.LoadAllClipCurves(cfg, archivePath);
            var filters = ScoreCatalogBuilder.LoadAllClipFilters(cfg);
            return new RageScoreAutomation(curves, filters);
        }
        catch
        {
            return null;
        }
    }

    IScoreLiveMixer IScoreLiveAudioProvider.CreateLiveMixer(
        string archivePath,
        ScorePiece piece,
        bool flatHeadroom,
        int channels,
        bool sequentialParts,
        object? automation)
    {
        var auto = automation as RageScoreAutomation;
        return new ScoreLiveMixer(
            archivePath,
            piece,
            flatHeadroom,
            channels,
            sequentialParts: sequentialParts,
            clipCurves: auto?.Curves,
            clipFilters: auto?.Filters);
    }

    ISoundDataProvider IScoreLiveAudioProvider.CreateTimelineProvider(
        string archivePath,
        ScorePiece piece,
        bool flatHeadroom,
        object? automation,
        CancellationToken cancellationToken)
    {
        var auto = automation as RageScoreAutomation;
        return new ScoreTimelineDataProvider(
            archivePath,
            piece,
            cancellationToken,
            flatHeadroom,
            auto?.Curves,
            auto?.Filters);
    }

    IReadOnlyList<ScoreStoryItem> IScoreStoryProvider.LoadStory(string path, MusicModel model, Action<string>? status)
    {
        var story = ScoreStoryLoader.Load(path, model, status);
        if (story is null) return [];
        return story.Events
            .Select(ev => new ScoreStoryItem(ev.Key, ev.Stages, ev.SectionKeys, ev))
            .ToList();
    }

    IReadOnlyList<ScoreStoryOutcome> IScoreStoryProvider.EvaluateOutcomes(
        ScoreStoryItem item,
        Func<uint, bool> hasPlayed,
        uint lastSectionKey)
    {
        if (item.NativeEvent is not StoryEvent ev) return [];
        return MusicStory.Outcomes(ev, hasPlayed, lastSectionKey)
            .Select(o => new ScoreStoryOutcome(o.SectionKey, o.Why, o.Action?.SyncCycle ?? 0, o.Action?.SyncAt ?? 0))
            .ToList();
    }

    List<ScorePart> IScoreStoryProvider.PartsOf(MusicScoreDef score, IReadOnlyList<ScoreSectionDef>? sections) =>
        ScoreEngine.PartsOf(score, sections);
}
