using Awc.Plugin.Rage.GameData;
using Awc.Core.Games;
using Awc.Plugin.Rage.Rpf;

namespace Awc.Plugin.Rage.Score;

/// <summary>Finds and parses a story pack's music chunk (SparkIV's MusicStory) for a catalog's sections.</summary>
public static class ScoreStoryLoader
{
    /// <summary>
    /// Reads the pack's music chunk (<c>dlcstory000_music_common.dat86.rel</c>): first the config blocks at the
    /// archive head, then the archive's zlib members (the story pack stores it as one).
    /// </summary>
    public static MusicStory? Load(string archivePath, MusicModel music, Action<string>? status = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(archivePath)) return null;

        status?.Invoke("Reading the story pack's config blocks…");
        try
        {
            foreach (var bytes in MetaFile.ReadConfigFiles(archivePath))
            {
                ct.ThrowIfCancellationRequested();
                if (TryParse(bytes, music) is { } story) return story;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
        }

        status?.Invoke("Scanning the story pack for its music chunk…");
        RpfIndex index;
        try
        {
            index = Rpf9Scanner.CachedScan(archivePath, null, ct).Index;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or RpfError)
        {
            return null;
        }

        int seen = 0;
        foreach (var entry in index.Entries.Where(e => e.Kind == "zlib"))
        {
            ct.ThrowIfCancellationRequested();
            status?.Invoke($"Trying zlib member {++seen} of {index.Entries.Count}…");
            byte[] data;
            try
            {
                data = Rpf9Scanner.ReadMember(archivePath, entry, ct);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or RpfError)
            {
                continue;
            }

            if (TryParse(data, music) is { } story) return story;
        }

        return null;
    }

    private static MusicStory? TryParse(byte[] data, MusicModel music)
    {
        try
        {
            var file = new MetaFile(data);
            return MusicStory.Handles(file) ? MusicStory.Parse(data, music) : null;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }
}
