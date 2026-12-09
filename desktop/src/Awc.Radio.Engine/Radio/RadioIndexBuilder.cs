using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awc.Core.Config;
using Awc.Core.Containers;
using Awc.Core.GameData;
using Awc.Core.Metadata;
using Awc.Core.Storage;
using Awc.Core.Textures;
using Awc.Radio.Engine.Dj;

namespace Awc.Radio.Engine.Radio;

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
        CancellationToken cancellationToken = default)
    {
        paths ??= AppPaths.Default;
        paths.EnsureDirectories();

        // 1. If AWC-Tool-next/cache/radio-index.json already has stations, load it immediately (and extract missing logos if ttpf provided).
        if (!string.IsNullOrWhiteSpace(ttpfPath) && File.Exists(ttpfPath))
        {
            onProgress?.Invoke(0.1, "Extracting station logos from ttdb_ui.ttpf…");
            StationLogoCatalog.ExtractMissingLogos(ttpfPath, paths);
        }

        var existing = RadioIndexLoader.Load(paths);
        if (existing.Stations.Count > 0)
        {
            foreach (var st in existing.Stations)
            {
                st.LogoPath = StationLogoCatalog.ResolveIconPath(st.Name, paths);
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
            var migrated = RadioIndexLoader.Load(paths);
            if (migrated.Stations.Count > 0)
            {
                NextJson.Save(paths.RadioIndexCacheFile, migrated);
                onProgress?.Invoke(1.0, $"Imported {migrated.Stations.Count} station(s) from Python AWC-Tool.");
                return migrated;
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

        // 4. Resolve track/station names from NameStore + audio.rpf config + cached credits
        onProgress?.Invoke(0.75, "Resolving station & track metadata…");
        var nameStore = new NameStore(paths.TrackNamesFile);
        var wantedIds = scan.Items.SelectMany(i => i.Streams).Select(s => s.Id).ToHashSet();

        try
        {
            var blobs = GameConfigReader.InflateConfigStreams(rpfPath);
            var cfgStrings = GameConfigReader.ExtractConfigStrings(blobs);
            var resolved = GameConfigReader.ResolveStreamIds(cfgStrings, wantedIds);
            foreach (var (sid, title) in resolved)
            {
                if (nameStore.Get(sid) is null)
                {
                    nameStore.Set(sid, title, string.Empty, string.Empty);
                }
            }
        }
        catch
        {
            // Non-fatal if archive has no zlib config header
        }

        // Group items by station name (from NameStore) or by physical archive group
        var stationMap = new Dictionary<string, RadioStationDefinition>(StringComparer.OrdinalIgnoreCase);
        var groupNames = NextJson.LoadOrDefault(paths.GroupNamesFile, () => new GroupNamesDto());
        string gkey = Path.GetFullPath(rpfPath).ToLowerInvariant();
        groupNames.Groups.TryGetValue(gkey, out var userGroupNames);

        foreach (var item in scan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var st in item.Streams)
            {
                if (st.Codec != Awc.Core.AwcConstants.OpusCodecId || st.Seconds < 5.0)
                {
                    continue;
                }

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

                if (st.Seconds >= 60.0)
                {
                    stationDef.Songs.Add(entry);
                }
                else
                {
                    stationDef.Jingles.Add(entry);
                }
            }
        }

        var stations = stationMap.Values
            .Where(s => s.Songs.Count > 0)
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 5. Read 0xBD cue-in points & DJ talk windows
        onProgress?.Invoke(0.88, "Reading 0xBD cues & DJ talk windows…");
        DjMetadataReader.PopulateCuesAndWindows(rpfPath, stations);

        // 6. Validate TTPF pool if provided
        if (!string.IsNullOrWhiteSpace(ttpfPath) && File.Exists(ttpfPath))
        {
            onProgress?.Invoke(0.94, "Checking station logos from ttdb_ui.ttpf…");
            try
            {
                using var pool = new TtpfTexturePool(ttpfPath);
                // Pool opened cleanly; existing cached PNGs in icons/ are automatically linked via FindCachedIcon.
            }
            catch
            {
                // Ignore unsupported TTPF files gracefully
            }
        }

        var doc = new RadioIndexDocument
        {
            SchemaVersion = NextJson.CurrentSchemaVersion,
            Stations = stations,
        };

        NextJson.Save(paths.RadioIndexCacheFile, doc);
        onProgress?.Invoke(1.0, $"Ready: {stations.Count} station(s), {stations.Sum(s => s.Songs.Count)} song(s).");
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
