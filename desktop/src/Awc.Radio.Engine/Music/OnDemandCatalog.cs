using Awc.Core.GameData;

namespace Awc.Radio.Engine.Music;

public enum MusicSortField
{
    Artist,
    Title,
    Station,
    Duration,
}

public sealed class OnDemandPlaylist
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string IconPath { get; init; } = string.Empty;
    public bool IsSingleStation { get; init; }
    public List<RadioTrackEntry> Tracks { get; init; } = [];
}

/// <summary>
/// Port of <c>radio/awc_radio_music.py</c>: On-Demand music catalog, sidebar playlists
/// (All Songs, per-station playlists, Soundtrack Album, Rusty Anchor Jukebox), search, sorting,
/// Shuffle, Repeat, and Queue navigation.
/// </summary>
public sealed class OnDemandCatalog
{
    public List<RadioTrackEntry> AllSongs { get; } = [];
    public List<OnDemandPlaylist> Playlists { get; } = [];

    public static OnDemandCatalog Build(
        IEnumerable<RadioStationDefinition> stations,
        IReadOnlyList<RadioTrackEntry>? soundtrackAlbum = null,
        IReadOnlyList<RadioTrackEntry>? rustyAnchorJukebox = null)
    {
        var catalog = new OnDemandCatalog();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stationPlaylists = new List<OnDemandPlaylist>();

        foreach (var st in stations.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            var realSongs = st.Songs.Where(IsSong).ToList();
            if (realSongs.Count == 0)
            {
                continue;
            }

            foreach (var s in realSongs)
            {
                if (seen.Add(s.Key))
                {
                    catalog.AllSongs.Add(s);
                }
            }

            stationPlaylists.Add(new OnDemandPlaylist
            {
                Id = $"station:{st.Name}",
                Name = st.Name,
                IconPath = st.LogoPath,
                IsSingleStation = true,
                Tracks = realSongs,
            });
        }

        catalog.Playlists.Add(new OnDemandPlaylist
        {
            Id = "all",
            Name = "All Songs",
            IsSingleStation = false,
            Tracks = catalog.AllSongs,
        });

        if (soundtrackAlbum is { Count: > 0 })
        {
            catalog.Playlists.Add(new OnDemandPlaylist
            {
                Id = "album",
                Name = "Grand Theft Auto VI: The Album",
                IsSingleStation = false,
                Tracks = [.. soundtrackAlbum],
            });
        }

        if (rustyAnchorJukebox is { Count: > 0 })
        {
            catalog.Playlists.Add(new OnDemandPlaylist
            {
                Id = "jukebox",
                Name = "Rusty Anchor Jukebox",
                IsSingleStation = false,
                Tracks = [.. rustyAnchorJukebox],
            });
        }

        catalog.Playlists.AddRange(stationPlaylists);
        return catalog;
    }

    public static bool IsSong(RadioTrackEntry tr) =>
        tr.Category == RadioCategory.Songs && !tr.IsShow && tr.Chapters.Count == 0;

    public static List<RadioTrackEntry> FilterAndSort(
        IEnumerable<RadioTrackEntry> items,
        string? query,
        MusicSortField sortBy = MusicSortField.Artist,
        bool descending = false)
    {
        IEnumerable<RadioTrackEntry> filtered = items;
        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            filtered = filtered.Where(t =>
                t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Artist.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Station.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        IOrderedEnumerable<RadioTrackEntry> ordered = sortBy switch
        {
            MusicSortField.Artist => descending
                ? filtered.OrderByDescending(t => t.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(t => t.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase),
            MusicSortField.Title => descending
                ? filtered.OrderByDescending(t => t.Title, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase),
            MusicSortField.Station => descending
                ? filtered.OrderByDescending(t => t.Station, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Artist, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(t => t.Station, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Artist, StringComparer.OrdinalIgnoreCase),
            MusicSortField.Duration => descending
                ? filtered.OrderByDescending(t => t.DurationSeconds)
                : filtered.OrderBy(t => t.DurationSeconds),
            _ => filtered.OrderBy(t => t.Artist, StringComparer.OrdinalIgnoreCase),
        };

        return ordered.ToList();
    }
}

public sealed class MusicQueue
{
    private readonly List<RadioTrackEntry> _tracks = [];
    private readonly Random _rng = new();

    public int CurrentIndex { get; private set; } = -1;
    public bool Shuffle { get; set; }
    public bool Repeat { get; set; }
    public IReadOnlyList<RadioTrackEntry> Tracks => _tracks;
    public RadioTrackEntry? Current => CurrentIndex >= 0 && CurrentIndex < _tracks.Count ? _tracks[CurrentIndex] : null;

    public void SetQueue(IEnumerable<RadioTrackEntry> tracks, int startIndex = 0)
    {
        _tracks.Clear();
        _tracks.AddRange(tracks);
        CurrentIndex = _tracks.Count == 0 ? -1 : Math.Clamp(startIndex, 0, _tracks.Count - 1);
    }

    public RadioTrackEntry? Next()
    {
        if (_tracks.Count == 0) return null;
        if (Shuffle)
        {
            CurrentIndex = _rng.Next(_tracks.Count);
            return Current;
        }

        if (CurrentIndex + 1 < _tracks.Count)
        {
            CurrentIndex++;
            return Current;
        }

        if (Repeat)
        {
            CurrentIndex = 0;
            return Current;
        }

        return null;
    }

    public RadioTrackEntry? Previous()
    {
        if (_tracks.Count == 0) return null;
        if (CurrentIndex > 0)
        {
            CurrentIndex--;
            return Current;
        }

        if (Repeat)
        {
            CurrentIndex = _tracks.Count - 1;
            return Current;
        }

        return Current;
    }
}
