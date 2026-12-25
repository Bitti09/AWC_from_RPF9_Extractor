using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awc.Plugin.Rage.Config;
using Awc.Plugin.Rage.Containers;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Metadata;
using Awc.Core.Storage;
using Awc.Plugin.Rage.Textures;
using Awc.Plugin.Rage;

namespace Awc.Plugin.Rage.Radio;

/// <summary>
/// Builds a full <see cref="RadioIndexDocument"/> directly from <c>audio.rpf</c> (and optional <c>ttdb_ui.ttpf</c> / <c>data.rpf</c>),
/// automatically reusing any existing scan cache in <c>AWC-Tool-next/cache/scans</c> or legacy <c>AWC-Tool/cache</c>
/// so users never wait for a redundant scan.
/// </summary>
public static class RadioIndexBuilder
{
    public static RadioIndexDocument LoadOrBuild(
        string rpfPath,
        string? ttpfPath,
        AppPaths? paths = null,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default,
        bool forceRebuild = false,
        Func<AppPaths, RadioIndexDocument>? loadExisting = null)
    {
        paths ??= AppPaths.Default;
        paths.EnsureDirectories();

        // 1. Extract missing station logos if ttpf provided (or auto-discovered beside audio.rpf)
        string effectiveTtpf = !string.IsNullOrWhiteSpace(ttpfPath) && File.Exists(ttpfPath)
            ? ttpfPath
            : StationLogoCatalog.FindPool(rpfPath);
        if (!string.IsNullOrWhiteSpace(effectiveTtpf))
        {
            onProgress?.Invoke(0.05, "Extracting station logos from ttdb_ui.ttpf…");
            StationLogoCatalog.ExtractMissingLogos(effectiveTtpf, paths);
        }

        if (!forceRebuild)
        {
            var existing = loadExisting is not null ? loadExisting(paths) : new RadioIndexDocument();
            if (existing.Stations.Count > 0)
            {
                foreach (var st in existing.Stations)
                {
                    st.LogoPath = StationLogoCatalog.ResolveIconPath(st.Name, paths);
                }
                foreach (var pod in existing.Podcasts)
                {
                    pod.CoverPath = StationLogoCatalog.ResolveIconPath(pod.Name, paths);
                }
                onProgress?.Invoke(1.0, $"Loaded {existing.Stations.Count} station(s) from cache.");
                return existing;
            }

            // 2. If legacy Python AWC-Tool/radio_index.json exists, migrate & load it immediately!
            string legacyIndex = Path.Combine(paths.LegacyRoot, "radio_index.json");
            if (File.Exists(legacyIndex))
            {
                onProgress?.Invoke(0.2, "Importing station index from Python AWC-Tool…");
                File.Copy(legacyIndex, paths.RadioIndexCacheFile, overwrite: true);
                var migrated = loadExisting is not null ? loadExisting(paths) : new RadioIndexDocument();
                if (migrated.Stations.Count > 0)
                {
                    NextJson.Save(paths.RadioIndexCacheFile, migrated);
                    onProgress?.Invoke(1.0, $"Imported {migrated.Stations.Count} station(s) from Python AWC-Tool.");
                    return migrated;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(rpfPath) || !File.Exists(rpfPath))
        {
            return new RadioIndexDocument();
        }

        // 3. Reuse legacy Python scan cache (<sha1>.json) if present so a 28 GB archive loads in ~1 s!
        CopyLegacyScanCacheIfMissing(rpfPath, paths);

        onProgress?.Invoke(0.05, $"Scanning {Path.GetFileName(rpfPath)}…");
        var scan = AwcScanner.ScanContainerCached(
            rpfPath,
            (frac, found, total) => onProgress?.Invoke(0.05 + frac * 0.65, $"Scanning archive… {found} music AWCs ({frac:P0})"),
            cancellationToken,
            useCache: true);

        cancellationToken.ThrowIfCancellationRequested();
        AwcScanner.AddGroups(scan.Items);

        // 4. Resolve track/station names from NameStore + audio.rpf config + data.rpf texts + cached credits
        onProgress?.Invoke(0.75, "Resolving station & track metadata…");
        var nameStore = new NameStore(paths.TrackNamesFile);
        var wantedIds = scan.Items.SelectMany(i => i.Streams).Select(s => s.Id).ToHashSet();

        Dictionary<uint, string> rawConfigNames = [];
        try
        {
            var (rawNames, cfgStations) = GameConfigReader.ReadNames(rpfPath, wantedIds);
            rawConfigNames = rawNames;
            if (cfgStations.Count > 0) NameStore.SaveStations(cfgStations);
            foreach (var (sid, rawName) in rawNames)
            {
                if (nameStore.Get(sid) is null)
                {
                    nameStore.Set(sid, GameConfigReader.PrettySlug(rawName), string.Empty, string.Empty);
                }
            }
        }
        catch
        {
            // Non-fatal if archive has no zlib config header
        }

        // Resolve official localized titles from data.rpf if present alongside audio.rpf
        try
        {
            var wantedTids = scan.Items
                .Where(i => i.TrackId is > 0)
                .Select(i => i.TrackId!.Value)
                .Distinct()
                .ToArray();
            if (wantedTids.Length > 0)
            {
                var texts = TextTableReader.ReadTitles(rpfPath, wantedTids);
                if (texts.Count > 0)
                {
                    foreach (var item in scan.Items)
                    {
                        if (item.TrackId is > 0 && texts.TryGetValue(item.TrackId.Value, out var tinfo))
                        {
                            foreach (var st in item.Streams)
                            {
                                var prev = nameStore.Get(st.Id);
                                string title = !string.IsNullOrWhiteSpace(tinfo.Title) ? tinfo.Title : (prev?.Title ?? string.Empty);
                                string artist = !string.IsNullOrWhiteSpace(tinfo.Artist) ? tinfo.Artist : (prev?.Artist ?? string.Empty);
                                nameStore.Set(st.Id, title, artist, prev?.Station ?? string.Empty);
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Non-fatal if data.rpf is absent
        }

        // Match cached Rockstar credits (exact JOAAT + fuzzy MatchNames) if credits cache exists
        List<CreditsSong> creditSongs = [];
        Dictionary<uint, (string Title, string Artist, string Station)> creditFound = [];
        try
        {
            if (File.Exists(paths.CreditsCacheFile))
            {
                string creditsText = File.ReadAllText(paths.CreditsCacheFile);
                creditSongs = CreditsMatcher.Parse(creditsText);
                if (creditSongs.Count > 0)
                {
                    var exact = CreditsMatcher.Match(creditSongs, wantedIds);
                    var fuzzy = rawConfigNames.Count > 0
                        ? CreditsMatcher.MatchNames(creditSongs, exact, rawConfigNames)
                        : [];
                    foreach (var (sid, m) in exact.Concat(fuzzy))
                    {
                        creditFound[sid] = m;
                        var prev = nameStore.Get(sid);
                        string title = !string.IsNullOrWhiteSpace(prev?.Title) && !string.IsNullOrWhiteSpace(prev.Artist) ? prev.Title : m.Title;
                        string artist = !string.IsNullOrWhiteSpace(prev?.Artist) ? prev.Artist : m.Artist;
                        string station = !string.IsNullOrWhiteSpace(prev?.Station) ? prev.Station : m.Station;
                        nameStore.Set(sid, title, artist, station);
                    }
                }
            }
        }
        catch
        {
            // Non-fatal if credits cache is absent/unreadable
        }

        // Try full 1:1 GameDataCatalog build directly from audio.rpf config (stations, rules, podcasts, news, jukeboxes)
        onProgress?.Invoke(0.80, "Building stations & programme rules from game config…");
        RadioIndexDocument doc;
        try
        {
            doc = GameDataCatalog.BuildFullRadioIndex(rpfPath, scan.Items, creditSongs, creditFound, rawConfigNames, paths);
        }
        catch
        {
            doc = new RadioIndexDocument { SchemaVersion = NextJson.CurrentSchemaVersion };
        }

        if (doc.Stations.Count == 0)
        {
            // Fallback for non-game / standalone AWC archives: group by NameStore station or physical group
            var stationMap = new Dictionary<string, RadioStationDefinition>(StringComparer.OrdinalIgnoreCase);
            var groupNames = NextJson.LoadOrDefault(paths.GroupNamesFile, () => new GroupNamesDto());
            string gkey = Path.GetFullPath(rpfPath).ToLowerInvariant();
            groupNames.Groups.TryGetValue(gkey, out var userGroupNames);

            foreach (var item in scan.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var st in item.Streams)
                {
                    if (st.Codec != Awc.Plugin.Rage.RageConstants.OpusCodecId || st.Seconds < 5.0) continue;

                    var rec = nameStore.Get(st.Id);
                    string stationName = !string.IsNullOrWhiteSpace(rec?.Station)
                        ? rec.Station
                        : (userGroupNames is not null && userGroupNames.TryGetValue(item.Group.ToString(), out string? ug) && !string.IsNullOrWhiteSpace(ug)
                            ? ug
                            : $"Station Group {item.Group:D2}");

                    if (!stationMap.TryGetValue(stationName, out var stationDef))
                    {
                        stationDef = new RadioStationDefinition
                        {
                            Name = stationName,
                            LogoPath = FindCachedIcon(paths.IconsDir, stationName),
                        };
                        stationMap[stationName] = stationDef;
                    }

                    var entry = new RadioTrackEntry
                    {
                        BaseOffset = item.BaseOffset,
                        Length = item.Length ?? 0,
                        StreamIndex = st.Index,
                        StreamId = st.Id,
                        DurationSeconds = st.Seconds,
                        Headroom = st.Headroom,
                        Channels = st.Channels,
                        Title = !string.IsNullOrWhiteSpace(rec?.Title) ? rec.Title : $"{stationName} #{st.Id:X8}",
                        Artist = rec?.Artist ?? string.Empty,
                        Station = stationName,
                        Category = st.Seconds >= 60.0 ? RadioCategory.Songs : RadioCategory.Jingles,
                    };

                    if (st.Seconds >= 60.0) stationDef.Songs.Add(entry);
                    else stationDef.Jingles.Add(entry);
                }
            }

            doc.Stations = stationMap.Values
                .Where(s => s.Songs.Count > 0)
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // 5. Name known unnamed recordings & build 57-track deluxe Soundtrack Album
        SoundtrackAlbum.NameKnown(doc.Stations);
        doc.Album = SoundtrackAlbum.FindAlbumTracks(scan.Items, doc.Stations);
        doc.AlbumName = AndroidPackExporter.AlbumDisplayName;

        // 6. Read 0xBD cue-in points, DJ windows, and speech containers
        onProgress?.Invoke(0.90, "Reading 0xBD cues, DJ talk windows & speech lines…");
        DjMetadataReader.PopulateCuesAndWindows(rpfPath, doc.Stations);
        var internalNames = new Dictionary<uint, HashSet<string>>();
        foreach (var (sid, rn) in rawConfigNames)
        {
            uint m = sid & Awc.Plugin.Rage.RageConstants.StreamIdMask;
            if (!internalNames.TryGetValue(m, out var set)) internalNames[m] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(rn.ToLowerInvariant());
        }
        DjMetadataReader.CollectSpeechAndWindows(rpfPath, scan.Items, doc.Stations, internalNames, cancellationToken);

        NextJson.Save(paths.RadioIndexCacheFile, doc);
        onProgress?.Invoke(1.0, $"Ready: {doc.Stations.Count} station(s), {doc.Stations.Sum(s => s.Songs.Count)} song(s), {doc.Podcasts.Count} podcast(s).");
        return doc;
    }

    private static void CopyLegacyScanCacheIfMissing(string rpfPath, AppPaths paths)
    {
        try
        {
            string target = AwcScanner.GetCacheFilePath(rpfPath);
            if (File.Exists(target)) return;

            byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(rpfPath).ToLowerInvariant()));
            string legacyCache = Path.Combine(paths.LegacyRoot, "cache", Convert.ToHexStringLower(hash) + ".json");
            if (File.Exists(legacyCache))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(legacyCache, target, overwrite: true);
            }
        }
        catch
        {
            // Ignore cache copy errors
        }
    }

    private static string FindCachedIcon(string iconsDir, string stationName) =>
        StationLogoCatalog.ResolveIconPath(stationName);
}
