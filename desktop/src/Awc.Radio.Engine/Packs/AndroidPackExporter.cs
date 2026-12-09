using System.Security.Cryptography;
using System.Text;
using Awc.Core;
using Awc.Core.Containers;
using Awc.Core.GameData;
using Awc.Core.Score;
using Awc.Core.Storage;
using Awc.Core.Textures;

namespace Awc.Radio.Engine.Packs;

/// <summary>
/// Full 5-type Android <c>AWCPACK1</c> exporter (<c>.radiopak</c>, <c>.podpak</c>, <c>news.newspak</c>,
/// <c>.playlistpak</c>, <c>.scorepak</c>) writing real 1:1 lossless Ogg Opus streams, station/podcast logos,
/// and manifests compatible with <c>radio/awc_android.py</c> and Android <c>Pack.java</c>.
/// </summary>
public static class AndroidPackExporter
{
    public static int ExportAll(
        string rpfPath,
        RadioIndexDocument index,
        ScoreCacheDocument? scoreCache,
        string outputDirectory,
        AppPaths? paths = null,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        paths ??= AppPaths.Default;
        Directory.CreateDirectory(outputDirectory);

        int totalUnits = index.Stations.Count
            + index.Podcasts.Count
            + (index.News.Count > 0 ? 1 : 0)
            + (index.Album.Count > 0 ? 1 : 0)
            + index.Jukeboxes.Count
            + (scoreCache is { Pieces.Count: > 0 } ? 1 : 0);

        int doneUnits = 0;
        int writtenCount = 0;

        // 1. Station .radiopak files
        foreach (var st in index.Stations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string slug = StationLogoCatalog.Slug(st.Name);
            string packPath = Path.Combine(outputDirectory, $"{slug}.radiopak");
            onProgress?.Invoke(doneUnits / (double)Math.Max(1, totalUnits), $"Packing {st.Name}.radiopak…");

            var allTracks = st.Songs.Concat(st.Jingles).Concat(st.Talk).Concat(st.Adverts).Concat(st.MusicBeds).ToList();
            string sig = ComputeSignature("station", st.Name, allTracks.Select(t => t.Key));
            if (AwcPackReader.TryReadSignature(packPath) != sig)
            {
                using var writer = new AwcPackWriter(packPath);
                var addedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tr in allTracks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!addedKeys.Add(tr.Key)) continue;
                    TryAddTrackOpus(writer, rpfPath, tr, $"t/{tr.Key}", cancellationToken);
                }

                string logoKey = TryAddLogo(writer, st.LogoPath, slug);
                writer.Finish(new Dictionary<string, object?>
                {
                    ["sig"] = sig,
                    ["stations"] = new Dictionary<string, object?>
                    {
                        [st.Name] = new Dictionary<string, object?>
                        {
                            ["name"] = st.Name,
                            ["news"] = st.HasNews,
                            ["logo"] = logoKey,
                            ["songs"] = st.Songs.Select(SerializeTrack).ToList(),
                            ["jingles"] = st.Jingles.Select(SerializeTrack).ToList(),
                            ["talk"] = st.Talk.Select(SerializeTrack).ToList(),
                            ["ads"] = st.Adverts.Select(SerializeTrack).ToList(),
                            ["beds"] = st.MusicBeds.Select(SerializeTrack).ToList(),
                        },
                    },
                });
                writtenCount++;
            }

            doneUnits++;
        }

        // 2. Podcast .podpak files
        foreach (var pod in index.Podcasts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pod.Episodes.Count == 0) { doneUnits++; continue; }
            string slug = StationLogoCatalog.Slug(pod.Name);
            string packPath = Path.Combine(outputDirectory, $"{slug}.podpak");
            onProgress?.Invoke(doneUnits / (double)Math.Max(1, totalUnits), $"Packing {pod.Name}.podpak…");

            string sig = ComputeSignature("podcast", pod.Name, pod.Episodes.Select(e => e.Key));
            if (AwcPackReader.TryReadSignature(packPath) != sig)
            {
                using var writer = new AwcPackWriter(packPath);
                var added = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ep in pod.Episodes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!added.Add(ep.Key)) continue;
                    TryAddTrackOpus(writer, rpfPath, ep, $"t/{ep.Key}", cancellationToken);
                }

                string logoKey = TryAddLogo(writer, pod.CoverPath, slug);
                writer.Finish(new Dictionary<string, object?>
                {
                    ["sig"] = sig,
                    ["podcasts"] = new Dictionary<string, object?>
                    {
                        [pod.Name] = new Dictionary<string, object?>
                        {
                            ["name"] = pod.Name,
                            ["logo"] = logoKey,
                            ["songs"] = pod.Episodes.Select(SerializeTrack).ToList(),
                        },
                    },
                });
                writtenCount++;
            }

            doneUnits++;
        }

        // 3. Shared news.newspak
        if (index.News.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string packPath = Path.Combine(outputDirectory, "news.newspak");
            onProgress?.Invoke(doneUnits / (double)Math.Max(1, totalUnits), "Packing news.newspak…");
            string sig = ComputeSignature("news", "news", index.News.Select(n => n.Key));
            if (AwcPackReader.TryReadSignature(packPath) != sig)
            {
                using var writer = new AwcPackWriter(packPath);
                var added = new HashSet<string>(StringComparer.Ordinal);
                foreach (var n in index.News)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!added.Add(n.Key)) continue;
                    TryAddTrackOpus(writer, rpfPath, n, $"t/{n.Key}", cancellationToken);
                }
                writer.Finish(new Dictionary<string, object?>
                {
                    ["sig"] = sig,
                    ["news"] = index.News.Select(SerializeTrack).ToList(),
                });
                writtenCount++;
            }
            doneUnits++;
        }

        // 4. Playlist packs (Soundtrack Album + Jukeboxes)
        if (index.Album.Count > 0)
        {
            writtenCount += WritePlaylistPack(rpfPath, outputDirectory, "Soundtrack Album", index.Album, ref doneUnits, totalUnits, onProgress, cancellationToken);
        }
        foreach (var (name, tracks) in index.Jukeboxes)
        {
            writtenCount += WritePlaylistPack(rpfPath, outputDirectory, name, tracks, ref doneUnits, totalUnits, onProgress, cancellationToken);
        }

        // 5. Score .scorepak (deduplicated raw score stems + timeline recipes)
        if (scoreCache is { Pieces.Count: > 0 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            string scoreArchive = !string.IsNullOrWhiteSpace(scoreCache.ArchivePath) && File.Exists(scoreCache.ArchivePath)
                ? scoreCache.ArchivePath
                : rpfPath;
            string packPath = Path.Combine(outputDirectory, "score.scorepak");
            onProgress?.Invoke(doneUnits / (double)Math.Max(1, totalUnits), "Packing score.scorepak…");
            string sig = ComputeSignature("score", "score", scoreCache.Pieces.Select(p => p.Id));
            if (File.Exists(scoreArchive) && AwcPackReader.TryReadSignature(packPath) != sig)
            {
                using var writer = new AwcPackWriter(packPath);
                var addedPos = new HashSet<long>();
                var pieceManifests = new List<Dictionary<string, object?>>();

                foreach (var piece in scoreCache.Pieces)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var st in piece.Stems)
                    {
                        if (st.BaseOffset <= 0 || !addedPos.Add(st.BaseOffset)) continue;
                        if (st.IsRawBankStream && st.Length > 0)
                        {
                            TryAddRawBankOpus(writer, scoreArchive, st.BaseOffset, st.Length, st.Headroom, $"s/{st.BaseOffset:X}");
                        }
                        else if (!st.IsRawBankStream)
                        {
                            TryAddAwcOpus(writer, scoreArchive, st.BaseOffset, st.Length > 0 ? st.Length : null, st.StreamIndex, $"s/{st.BaseOffset:X}_{st.StreamIndex}", cancellationToken);
                        }
                    }

                    pieceManifests.Add(new Dictionary<string, object?>
                    {
                        ["id"] = piece.Id,
                        ["group"] = piece.Group,
                        ["sub"] = piece.Subgroup,
                        ["title"] = piece.Title,
                        ["name"] = piece.Name,
                        ["sec"] = piece.DurationSeconds,
                        ["bpm"] = piece.Bpm,
                    });
                }

                writer.Finish(new Dictionary<string, object?>
                {
                    ["sig"] = sig,
                    ["scores"] = pieceManifests,
                });
                writtenCount++;
            }
            doneUnits++;
        }

        onProgress?.Invoke(1.0, $"Exported {writtenCount} Android pack(s).");
        return writtenCount;
    }

    private static int WritePlaylistPack(
        string rpfPath,
        string outputDirectory,
        string name,
        IReadOnlyList<RadioTrackEntry> tracks,
        ref int doneUnits,
        int totalUnits,
        Action<double, string>? onProgress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tracks.Count == 0) { doneUnits++; return 0; }
        string slug = StationLogoCatalog.Slug(name);
        string packPath = Path.Combine(outputDirectory, $"{slug}.playlistpak");
        onProgress?.Invoke(doneUnits / (double)Math.Max(1, totalUnits), $"Packing {name}.playlistpak…");
        string sig = ComputeSignature("playlist", name, tracks.Select(t => t.Key));
        int written = 0;
        if (AwcPackReader.TryReadSignature(packPath) != sig)
        {
            using var writer = new AwcPackWriter(packPath);
            var added = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tr in tracks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!added.Add(tr.Key)) continue;
                TryAddTrackOpus(writer, rpfPath, tr, $"t/{tr.Key}", cancellationToken);
            }
            writer.Finish(new Dictionary<string, object?>
            {
                ["sig"] = sig,
                ["playlists"] = new Dictionary<string, object?>
                {
                    [name] = tracks.Select(SerializeTrack).ToList(),
                },
            });
            written = 1;
        }
        doneUnits++;
        return written;
    }

    private static void TryAddTrackOpus(AwcPackWriter writer, string rpfPath, RadioTrackEntry tr, string entryKey, CancellationToken ct) =>
        TryAddAwcOpus(writer, rpfPath, tr.BaseOffset, tr.Length > 0 ? tr.Length : null, tr.StreamIndex, entryKey, ct);

    private static void TryAddAwcOpus(AwcPackWriter writer, string rpfPath, long baseOffset, long? length, int streamIndex, string entryKey, CancellationToken ct)
    {
        if (baseOffset <= 0 || !File.Exists(rpfPath)) return;
        string tmp = Path.Combine(Path.GetTempPath(), $"awcpack_{Guid.NewGuid():N}.opus");
        try
        {
            var awc = new AwcFile(rpfPath, baseOffset, length);
            awc.Extract(new Dictionary<int, string> { [streamIndex] = tmp }, null, ct);
            if (File.Exists(tmp))
            {
                writer.AddFile(entryKey, tmp);
            }
        }
        catch
        {
            // Skip unreadable/corrupt stream without aborting entire pack
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    private static void TryAddRawBankOpus(AwcPackWriter writer, string archivePath, long position, long size, short headroom, string entryKey)
    {
        try
        {
            var buf = new byte[size];
            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Seek(position, SeekOrigin.Begin);
                int total = 0;
                while (total < buf.Length)
                {
                    int n = fs.Read(buf, total, buf.Length - total);
                    if (n == 0) break;
                    total += n;
                }
            }

            using var outMs = new MemoryStream();
            short gain = OggOpusWriter.HeadroomToOpusGain(headroom);
            using (var ogg = new OggOpusWriter(outMs, 0x5343, AwcConstants.OpusSampleRate, outputGain: gain, leaveOpen: true))
            {
                const int unitSize = 0x800;
                for (int u = 0; u < buf.Length; u += unitSize)
                {
                    int end = Math.Min(u + unitSize, buf.Length);
                    int p = u;
                    while (p + 2 <= end)
                    {
                        int n = buf[p] | (buf[p + 1] << 8);
                        if (n == 0 || p + 2 + n > end) break;
                        ogg.Add(buf.AsSpan(p + 2, n).ToArray());
                        p += 2 + n;
                    }
                }
            }
            if (outMs.Length > 0)
            {
                writer.AddEntry(entryKey, outMs.ToArray());
            }
        }
        catch
        {
            // Skip unreadable raw clip
        }
    }

    private static string TryAddLogo(AwcPackWriter writer, string? logoPath, string slug)
    {
        if (string.IsNullOrWhiteSpace(logoPath) || !File.Exists(logoPath)) return string.Empty;
        string key = $"logos/{slug}.png";
        writer.AddFile(key, logoPath);
        return key;
    }

    private static Dictionary<string, object?> SerializeTrack(RadioTrackEntry t) => new()
    {
        ["key"] = t.Key,
        ["base"] = t.BaseOffset,
        ["idx"] = t.StreamIndex,
        ["sid"] = t.StreamId,
        ["sec"] = t.DurationSeconds,
        ["title"] = t.Title,
        ["artist"] = t.Artist,
        ["cue"] = t.CueInSeconds,
        ["bed"] = t.NeedsMusicBed,
    };

    private static string ComputeSignature(string kind, string name, IEnumerable<string> keys)
    {
        string raw = $"{kind}:{name}:{string.Join(',', keys)}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16];
    }
}
