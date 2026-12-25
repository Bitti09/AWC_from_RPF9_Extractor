using Awc.Core.Games;

namespace Awc.Radio.Engine.Music;

public enum MusicSortField
{
    Artist,
    Title,
    Station,
    Duration,
}

public enum RepeatMode
{
    Off,
    All,
    One,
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
/// (All Songs, Soundtrack Album, separate Jukeboxes, per-station playlists), multi-token search,
/// sorting, Fisher-Yates Shuffle deck, 3-state Repeat (Off / All / One), and Queue navigation.
/// </summary>
public sealed class OnDemandCatalog
{
    public List<RadioTrackEntry> AllSongs { get; } = [];
    public List<OnDemandPlaylist> Playlists { get; } = [];

    public static OnDemandCatalog Build(
        IEnumerable<RadioStationDefinition> stations,
        IReadOnlyList<RadioTrackEntry>? soundtrackAlbum = null,
        IReadOnlyList<RadioTrackEntry>? jukeboxTracks = null,
        string? albumName = null) =>
        Build(
            stations,
            soundtrackAlbum,
            jukeboxTracks is { Count: > 0 }
                ? new Dictionary<string, List<RadioTrackEntry>> { ["Jukebox"] = [.. jukeboxTracks] }
                : null,
            albumName);

    public static OnDemandCatalog Build(
        IEnumerable<RadioStationDefinition> stations,
        IReadOnlyList<RadioTrackEntry>? soundtrackAlbum,
        IReadOnlyDictionary<string, List<RadioTrackEntry>>? jukeboxes,
        string? albumName = null)
    {
        var catalog = new OnDemandCatalog();
        var seen = new HashSet<(string Title, string Artist)>();
        var stationPlaylists = new List<OnDemandPlaylist>();

        foreach (var st in stations.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (st.Rules?.IsTalkRadio == true) continue;
            var realSongs = st.Songs.Where(IsSong).ToList();
            if (realSongs.Count == 0)
            {
                continue;
            }

            foreach (var s in realSongs)
            {
                var dedupKey = (s.Title.Trim().ToLowerInvariant(), s.Artist.Trim().ToLowerInvariant());
                if (seen.Add(dedupKey))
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
                Name = string.IsNullOrWhiteSpace(albumName) ? "Soundtrack Album" : albumName,
                IsSingleStation = false,
                Tracks = [.. soundtrackAlbum],
            });
        }

        if (jukeboxes is { Count: > 0 })
        {
            foreach (var (name, tracks) in jukeboxes.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (tracks.Count == 0) continue;
                catalog.Playlists.Add(new OnDemandPlaylist
                {
                    Id = $"jukebox:{name}",
                    Name = name,
                    IsSingleStation = false,
                    Tracks = [.. tracks],
                });
            }
        }

        catalog.Playlists.AddRange(stationPlaylists);
        return catalog;
    }

    /// <summary>
    /// Port of <c>awc_radio_music._is_song</c>: excludes talk shows, long mixes (>20 min),
    /// multi-chapter mixes, missing artists, and unnamed/placeholder tracks.
    /// </summary>
    public static bool IsSong(RadioTrackEntry tr)
    {
        if (tr.Category != RadioCategory.Songs || tr.IsShow || tr.Chapters.Count > 0) return false;
        if (tr.DurationSeconds > 1200.0) return false;
        if (string.IsNullOrWhiteSpace(tr.Artist)) return false;
        if (string.IsNullOrWhiteSpace(tr.Title) || tr.Title.Equals("Unknown track", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public static List<RadioTrackEntry> FilterAndSort(
        IEnumerable<RadioTrackEntry> items,
        string? query,
        MusicSortField sortBy = MusicSortField.Artist,
        bool descending = false)
    {
        IEnumerable<RadioTrackEntry> filtered = items;
        if (!string.IsNullOrWhiteSpace(query))
        {
            // Multi-token search (every whitespace-separated token must match title, artist, or station)
            var tokens = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            filtered = filtered.Where(t =>
            {
                foreach (string tok in tokens)
                {
                    if (!t.Title.Contains(tok, StringComparison.OrdinalIgnoreCase) &&
                        !t.Artist.Contains(tok, StringComparison.OrdinalIgnoreCase) &&
                        !t.Station.Contains(tok, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
                return true;
            });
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
    private readonly List<int> _order = [];
    private readonly Random _rng = new();
    private int _orderPos = -1;
    private bool _shuffle;

    public int CurrentIndex => _orderPos >= 0 && _orderPos < _order.Count ? _order[_orderPos] : -1;

    public bool Shuffle
    {
        get => _shuffle;
        set
        {
            if (_shuffle == value) return;
            _shuffle = value;
            RebuildOrder(keepCurrent: true);
        }
    }

    public RepeatMode RepeatMode { get; set; } = RepeatMode.Off;

    public bool Repeat
    {
        get => RepeatMode != RepeatMode.Off;
        set => RepeatMode = value ? RepeatMode.All : RepeatMode.Off;
    }

    public IReadOnlyList<RadioTrackEntry> Tracks => _tracks;
    public RadioTrackEntry? Current => CurrentIndex >= 0 && CurrentIndex < _tracks.Count ? _tracks[CurrentIndex] : null;

    public RadioTrackEntry? PeekNext()
    {
        if (_order.Count == 0) return null;
        if (RepeatMode == RepeatMode.One) return Current;
        if (_orderPos + 1 < _order.Count) return _tracks[_order[_orderPos + 1]];
        if (RepeatMode == RepeatMode.All) return _tracks[_order[0]];
        return null;
    }

    public void SetQueue(IEnumerable<RadioTrackEntry> tracks, int startIndex = 0)
    {
        _tracks.Clear();
        _tracks.AddRange(tracks);
        if (_tracks.Count == 0)
        {
            _order.Clear();
            _orderPos = -1;
            return;
        }
        int clamped = Math.Clamp(startIndex, 0, _tracks.Count - 1);
        RebuildOrder(keepCurrent: false, explicitCurrent: clamped);
    }

    public RadioTrackEntry? Next(bool manual = false)
    {
        if (_order.Count == 0) return null;
        if (!manual && RepeatMode == RepeatMode.One)
        {
            return Current;
        }

        if (_orderPos + 1 < _order.Count)
        {
            _orderPos++;
            return Current;
        }

        if (RepeatMode == RepeatMode.All || (manual && RepeatMode == RepeatMode.One))
        {
            if (_shuffle && _tracks.Count > 1)
            {
                int prevTrack = CurrentIndex;
                RebuildOrder(keepCurrent: false);
                if (_order[0] == prevTrack)
                {
                    (_order[0], _order[^1]) = (_order[^1], _order[0]);
                }
            }
            _orderPos = 0;
            return Current;
        }

        return null;
    }

    public RadioTrackEntry? Previous()
    {
        if (_order.Count == 0) return null;
        if (_orderPos > 0)
        {
            _orderPos--;
            return Current;
        }

        if (RepeatMode == RepeatMode.All)
        {
            _orderPos = _order.Count - 1;
            return Current;
        }

        return Current;
    }

    private void RebuildOrder(bool keepCurrent, int explicitCurrent = 0)
    {
        int curTrack = keepCurrent ? CurrentIndex : explicitCurrent;
        _order.Clear();
        for (int i = 0; i < _tracks.Count; i++) _order.Add(i);

        if (_shuffle && _order.Count > 1)
        {
            // Fisher-Yates shuffle
            for (int i = _order.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (_order[i], _order[j]) = (_order[j], _order[i]);
            }
            if (curTrack >= 0 && curTrack < _tracks.Count)
            {
                int idx = _order.IndexOf(curTrack);
                if (idx > 0)
                {
                    (_order[0], _order[idx]) = (_order[idx], _order[0]);
                }
                _orderPos = 0;
            }
            else
            {
                _orderPos = 0;
            }
        }
        else
        {
            _orderPos = _order.Count == 0 ? -1 : Math.Clamp(curTrack, 0, _order.Count - 1);
        }
    }
}
