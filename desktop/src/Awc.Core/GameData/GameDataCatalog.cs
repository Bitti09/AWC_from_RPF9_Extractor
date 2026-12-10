using System.Buffers.Binary;
using System.Text;
using Awc.Core.Hashing;

namespace Awc.Core.GameData;

/// <summary>
/// One track of the game config (<c>awc_gamedata.Track</c> namedtuple):
/// <c>wave = (bank hash, stream hash)</c>, title, artists, is-music flag and list category kind.
/// </summary>
public sealed record GameTrack(
    (uint BankHash, uint StreamHash) Wave,
    string Title,
    List<string> Artists,
    bool Music,
    string Kind = "");

/// <summary>
/// 1:1 ports of the <c>extractor/awc_gamedata.py</c> catalog helpers the score builder needs:
/// <c>parse_places</c>, <c>parse_news</c>, <c>catalog</c>, <c>parse_podcasts</c>, <c>_wave</c>,
/// plus the <c>PLACE_NAMES</c> / <c>MENU_MUSIC</c> tables.
/// </summary>
public static class GameDataCatalog
{
    /// <summary>Python <c>TYPE_TITLE</c> etc. (already on <see cref="MetaFile"/>); local aliases for readability.</summary>
    private const byte TypeListOfLists = MetaFile.TypeListOfLists;
    private const byte TypeTrack = MetaFile.TypeTrack;
    private const byte TypeStation = MetaFile.TypeStation;
    private const byte TypeTrackList = MetaFile.TypeTrackList;
    private const byte SoundWrapper = MetaFile.SoundWrapper;
    private const byte SoundSimple = MetaFile.SoundSimple;

    private const uint MusicCategory = 0x2BE42A81;

    private static readonly Dictionary<uint, string> Categories = BuildCategories();

    private static Dictionary<uint, string> BuildCategories()
    {
        var map = new Dictionary<uint, string>();
        foreach (var k in new[]
        {
            "music", "advert", "ident", "dj_banter", "dj_banter_night", "dj_banter_to_ads", "dj_banter_from_ads",
            "dj_banter_from_news", "dj_banter_story", "music_bed", "music_night", "music_dj2", "music_b",
            "showintro", "showintro_night", "showintro_dj2", "showoutro", "showoutro_night", "showoutro_dj2",
            "ident_night", "ident_b", "talk", "talk_night", "news",
        })
        {
            map[Joaat.Hash("radio_track_category_" + k)] = k;
        }

        map[0xF8BF94E8] = "segment";
        map[0x20E2BCB0] = "segment";
        map[0x35224942] = "music_night2";
        return map;
    }

    private static readonly uint NewsCategory = Joaat.Hash("radio_track_category_news");

    public static readonly IReadOnlyDictionary<uint, string> MusicStations = BuildMusicStations();
    public static readonly IReadOnlyDictionary<uint, (string Name, string Prefix, Dictionary<string, string> Shows)> TalkStations = BuildTalkStations();

    private static Dictionary<uint, string> BuildMusicStations()
    {
        var map = new Dictionary<uint, string>();
        foreach (var (key, name) in new (string, string)[]
        {
            ("radio_circoloco", "Circoloco Records Radio"), ("radio_cocoteo_fm", "Cocoteo FM"),
            ("radio_dirty_south_classics", "Dirty South Classics"), ("radio_emotion", "Emotion 98.3"),
            ("radio_flash_fm", "Flash FM"), ("radio_honey_fm", "Honey FM"),
            ("radio_kaleidoscope_fm", "Kaleidoscope FM"), ("radio_la_ola", "Radio La Ola"),
            ("radio_leonida_jazz_radio", "Leonida Jazz Radio"), ("radio_stockyard_fm", "Stockyard FM"),
            ("radio_symphony_fm", "Symphony FM"), ("radio_the_chamber", "The Chamber 106.6"),
            ("radio_v_rock", "V-Rock"), ("radio_vcrr", "Vice City Rap Radio"), ("radio_vice_city_fm", "Vice City FM"),
        })
        {
            map[Joaat.Hash(key)] = name;
        }

        map[0xF3992334] = "Afrobank FM";
        map[0xF2082835] = "Back Country Radio";
        map[0xBD3EE99F] = "Gloriana Blues Radio";
        map[0xD62AB46E] = "Worldwide FM";
        return map;
    }

    private static Dictionary<uint, (string, string, Dictionary<string, string>)> BuildTalkStations()
    {
        return new()
        {
            [Joaat.Hash("radio_wktt")] = ("WKTT Talk Radio", "wktt", new() { ["bastion"] = "The Richard Bastion Show", ["hitthebricks"] = "Hit the Bricks" }),
            [Joaat.Hash("radio_the_wipe")] = ("The Wipe Talk Radio", "thewipe", new()
            {
                ["askdrnita"] = "Ask Dr. Nita", ["elotrolado"] = "El Otro Lado", ["shegotassets"] = "She Got Assets",
            }),
        };
    }

    /// <summary>Python <c>VIEW_OBJECTS</c>: station objects and track lists the extractor assigns to stations/clubs.</summary>
    public static readonly (string Key, string Name)[] ViewObjects =
    [
        ("radio_on_u", "Radio On-U"), ("radio_wwfm", "Worldwide FM"), ("radio_the_vault", "The Vault Radio"),
        ("radio_mudclub", "Thrillbilly Mud Club"),
    ];

    public static readonly (string Key, string Name)[] ViewLists =
    [
        ("club_joh_bodega", "Jack of Hearts"), ("club_joh_tracks", "Jack of Hearts"), ("club_vyb_stevie_j", "VYB"),
        ("dj_mixes_the_vault", "The Vault (Club)"), ("haitian_mixtape", "The Sniper Of La Perle"),
    ];

    public static readonly (string Key, string Name)[] Podcasts =
    [
        ("drunk_kings", "Drunk Kings"), ("final_act", "Final Act"), ("fmm", "Fuck Marry Murder"),
        ("safetrap", "The Safe Trap"), ("vice_city_true_stories", "Vice City True Stories"),
    ];

    /// <summary>Python <c>VENUE_PLAYLISTS</c>: (object name, venue name).</summary>
    public static readonly (string Key, string Name)[] VenuePlaylists =
    [
        ("radio_mudclub", "Thrillbilly Mud Club"),
    ];

    /// <summary>Python <c>MENU_MUSIC</c>: (where, title, artist, stream IDs - several are layers).</summary>
    public static readonly (string Where, string Title, string Artist, uint[] Ids)[] MenuMusic =
    [
        ("Main menu", "Welcome to Leonida", "Overmono",
        [
            0x0424C938, 0x0CC8DA81, 0x1A96F61D, 0x1FC6007C, 0x1F093F02, 0x1D5BDD88, 0x0C0A652D, 0x07D97F8C,
        ]),
        ("Loading screens", "Banshee", "Overmono", [0x1F43EB8A]),
        ("Loading screens", "Eighty Eight Comet", "Overmono", [0x0CE4A454]),
        ("Loading screens", "Granforma", "Overmono", [0x1F314691]),
        ("Loading screens", "Windsor Drop", "Overmono", [0x0F89E4A7]),
    ];

    /// <summary>Python <c>PLACE_NAMES</c>.</summary>
    public static readonly Dictionary<uint, string> PlaceNames = BuildPlaceNames();

    private static Dictionary<uint, string> BuildPlaceNames()
    {
        var map = new Dictionary<uint, string>();
        foreach (var (key, name) in new (string, string)[]
        {
            ("muzak", "Muzak"), ("muzak_backbeat", "Muzak Backbeat"), ("muzak_country", "Muzak Country"),
            ("muzak_latin_classic", "Muzak Latin Classic"), ("muzak_latin_modern", "Muzak Latin Modern"),
            ("muzak_soft_rock", "Muzak Soft Rock"), ("hotel_lobby_generic", "Hotel Lobby"), ("minigolf", "Minigolf"),
            ("cellerica", "Cellerica"), ("clb_evi_dungeon", "Club EVI Dungeon"), ("kolt", "Kolt"), ("vcrr", "VCRR"),
        })
        {
            map[Joaat.Hash("hidden_radio_" + key)] = name;
        }

        map[0xC74B75F4] = "Bear Collector";
        return map;
    }

    // ------------------------------------------------------------------ shared parse helpers
    private static uint U32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(o, 4));

    private static (MetaFile Game, List<MetaFile> Metas) GameFile(IEnumerable<byte[]> files)
    {
        var metas = new List<MetaFile>();
        foreach (var data in files)
        {
            try { metas.Add(new MetaFile(data)); }
            catch { /* not a metadata file */ }
        }

        MetaFile? game = null;
        foreach (var m in metas)
        {
            var d = m.Get(Joaat.Hash("radio_flash_fm"));
            if (!d.IsEmpty && d[0] == TypeStation) { game = m; break; }
        }

        return (game!, metas);
    }

    /// <summary>Python <c>_wave(sounds, name_hash)</c>: (bank hash, stream hash) of a track sound, or null.</summary>
    public static (uint BankHash, uint StreamHash)? Wave(MetaFile sounds, uint nameHash)
    {
        var d = sounds.Get(nameHash);
        if (d.Length < 5 || d[0] != SoundWrapper || d[^5] != 1) return null;
        d = sounds.Follow(U32(d, d.Length - 4));
        if (d.IsEmpty || d[0] != SoundSimple) return null;

        for (int count = 8; count >= 0; count--)
        {
            int p = d.Length - 1 - 4 * count;
            if (p < 10 || d[p] != count) continue;
            bool ok = true;
            for (int i = 0; i < count; i++)
            {
                if (U32(d, p + 1 + 4 * i) >= (uint)sounds.Refs.Count) { ok = false; break; }
            }
            if (ok) return (U32(d, p - 10), U32(d, p - 6));
        }
        return null;
    }

    private static (string Title, List<string> Artists) Title(MetaFile game, uint refIndex)
    {
        var d = refIndex == MetaFile.NoneRef ? ReadOnlySpan<byte>.Empty : game.Follow(refIndex);
        if (d.IsEmpty || d[0] != MetaFile.TypeTitle) return (string.Empty, []);
        var artists = new List<string>();
        if (d.Length >= 100)
        {
            for (int k = 0; k < Math.Min(U32(d, 96), 16u); k++)
            {
                if (104 + 8 * k > d.Length) break;
                var a = game.Follow(U32(d, 100 + 8 * k));
                if (!a.IsEmpty && a[0] == MetaFile.TypeArtist) artists.Add(CStr(a[5..]));
            }
        }
        return (CStr(d.Slice(12, Math.Min(96, d.Length) - 12)), artists);
    }

    private static string CStr(ReadOnlySpan<byte> s)
    {
        int nul = s.IndexOf((byte)0);
        return Encoding.Latin1.GetString(nul >= 0 ? s[..nul] : s);
    }

    private static void Tracks(MetaFile game, MetaFile sounds, uint refIndex, bool music, HashSet<uint> seen, List<GameTrack> outp, string kind = "")
    {
        uint? h = game.HashAt(refIndex);
        if (h is null) return;
        var d = game.Get(h.Value);
        if (d.IsEmpty || seen.Contains(h.Value)) return;
        seen.Add(h.Value);
        if (d[0] == TypeTrack && d.Length >= 16)
        {
            uint? soundHash = game.HashAt(U32(d, 12));
            var wave = soundHash is null ? null : Wave(sounds, soundHash.Value);
            if (wave is null) return;
            var (title, artists) = Title(game, d.Length >= 20 ? U32(d, 16) : MetaFile.NoneRef);
            outp.Add(new GameTrack(wave.Value, title, artists, music, kind));
        }
        else if (d[0] == TypeListOfLists)
        {
            for (int k = 0; k < U32(d, 8); k++)
            {
                Tracks(game, sounds, U32(d, 12 + 4 * k), music, seen, outp, kind);
            }
        }
        else if (d[0] == TypeTrackList)
        {
            var category = game.HashAt(U32(d, 8));
            if (category is not null)
            {
                kind = Categories.TryGetValue(category.Value, out var cat) ? cat : $"{category.Value:X8}";
            }
            if (U32(d, 68) != MetaFile.NoneRef) Tracks(game, sounds, U32(d, 68), music, seen, outp, kind);
            for (int k = 0; k < U32(d, 72); k++)
            {
                Tracks(game, sounds, U32(d, 76 + 4 * k), music, seen, outp, kind);
            }
        }
    }

    private static List<(uint BankHash, uint StreamHash)> Layers(MetaFile sounds, uint? nameHash)
    {
        if (nameHash is null) return [];
        var d = sounds.Get(nameHash.Value);
        if (d.IsEmpty || d[0] != SoundWrapper) return [];
        for (int count = 8; count >= 1; count--)
        {
            int p = d.Length - 1 - 4 * count;
            if (p < 1 || d[p] != count) continue;
            bool bad = false;
            for (int i = 0; i < count; i++)
            {
                if (U32(d, p + 1 + 4 * i) >= (uint)sounds.Refs.Count) { bad = true; break; }
            }
            if (bad) continue;
            var outp = new List<(uint, uint)>();
            for (int i = 0; i < count; i++)
            {
                var s = sounds.Follow(U32(d, p + 1 + 4 * i));
                if (s.IsEmpty || s[0] != SoundSimple) { outp.Clear(); break; }
                bool found = false;
                for (int n = 8; n >= 0; n--)
                {
                    int q = s.Length - 1 - 4 * n;
                    if (q >= 10 && s[q] == n)
                    {
                        bool ok = true;
                        for (int k = 0; k < n; k++)
                        {
                            if (U32(s, q + 1 + 4 * k) >= (uint)sounds.Refs.Count) { ok = false; break; }
                        }
                        if (ok) { outp.Add((U32(s, q - 10), U32(s, q - 6))); found = true; break; }
                    }
                }
                if (!found) { outp.Clear(); break; }
            }
            if (outp.Count == count) return outp;
        }
        return [];
    }

    private static void ClubTracks(MetaFile game, MetaFile sounds, uint? nameHash, HashSet<uint> seen, List<List<(uint BankHash, uint StreamHash)>> outp)
    {
        if (nameHash is null) return;
        var d = game.Get(nameHash.Value);
        if (d.IsEmpty || seen.Contains(nameHash.Value)) return;
        seen.Add(nameHash.Value);
        if (d[0] == TypeTrack && d.Length >= 16)
        {
            var layers = Layers(sounds, game.HashAt(U32(d, 12)));
            if (layers.Count > 0) outp.Add(layers);
        }
        else if (d[0] == TypeListOfLists)
        {
            for (int k = 0; k < U32(d, 8); k++)
            {
                ClubTracks(game, sounds, game.HashAt(U32(d, 12 + 4 * k)), seen, outp);
            }
        }
        else if (d[0] == TypeTrackList)
        {
            if (U32(d, 68) != MetaFile.NoneRef) ClubTracks(game, sounds, game.HashAt(U32(d, 68)), seen, outp);
            for (int k = 0; k < U32(d, 72); k++)
            {
                ClubTracks(game, sounds, game.HashAt(U32(d, 76 + 4 * k)), seen, outp);
            }
        }
    }

    private static Dictionary<string, List<(uint BankHash, uint StreamHash)>> ListWaves(List<byte[]> files, (string ListName, string Name)[] lists)
    {
        var (game, metas) = GameFile(files);
        if (game is null) return [];
        var found = new Dictionary<string, List<uint?>>();
        foreach (var (listName, name) in lists)
        {
            if (!found.TryGetValue(name, out var outp)) { outp = []; found[name] = outp; }
            WalkWaves(game, Joaat.Hash(listName), new HashSet<uint>(), outp);
        }

        var probe = found.Values.SelectMany(x => x).ToList();
        if (probe.Count == 0) return [];
        var sounds = metas.MaxBy(m => probe.Count(h => h is not null && m.Index.ContainsKey(h.Value)))!;
        var res = new Dictionary<string, List<(uint, uint)>>();
        foreach (var (name, hs) in found)
        {
            var waves = new List<(uint, uint)>();
            foreach (var h in hs)
            {
                var w = h is null ? null : Wave(sounds, h.Value);
                if (w is not null) waves.Add(w.Value);
            }
            if (waves.Count > 0) res[name] = waves;
        }
        return res;
    }

    private static void WalkWaves(MetaFile game, uint? nameHash, HashSet<uint> seen, List<uint?> outp)
    {
        if (nameHash is null) return;
        var d = game.Get(nameHash.Value);
        if (d.IsEmpty || seen.Contains(nameHash.Value)) return;
        seen.Add(nameHash.Value);
        if (d[0] == TypeTrack && d.Length >= 16)
        {
            var h = game.HashAt(U32(d, 12));
            if (h is not null) outp.Add(h.Value);
        }
        else if (d[0] == TypeListOfLists)
        {
            for (int k = 0; k < U32(d, 8); k++)
            {
                WalkWaves(game, game.HashAt(U32(d, 12 + 4 * k)), seen, outp);
            }
        }
        else if (d[0] == TypeTrackList)
        {
            if (U32(d, 68) != MetaFile.NoneRef) WalkWaves(game, game.HashAt(U32(d, 68)), seen, outp);
            for (int k = 0; k < U32(d, 72); k++)
            {
                WalkWaves(game, game.HashAt(U32(d, 76 + 4 * k)), seen, outp);
            }
        }
    }

    /// <summary>Python <c>parse_podcasts(files)</c>: podcast name -> (bank, stream) per episode, in order.</summary>
    public static Dictionary<string, List<(uint BankHash, uint StreamHash)>> ParsePodcasts(IEnumerable<byte[]> files) =>
        ListWaves([.. files], [.. Podcasts.Select(p => ($"core.radiostation.podcast_{p.Key}_talk", p.Name))]);

    /// <summary>
    /// Python <c>catalog(files)</c>: station name -> tracks of everything the config assigns to a station or club.
    /// <see cref="GameTrack.Kind"/> is the category of its list.
    /// </summary>
    public static Dictionary<string, List<GameTrack>> Catalog(IEnumerable<byte[]> files)
    {
        var fileBlobs = files as List<byte[]> ?? [.. files];
        var (game, metas) = GameFile(fileBlobs);
        if (game is null) return [];
        var stations = new Dictionary<uint, string>();
        foreach (var (h, n) in MusicStations) stations[h] = n;
        foreach (var (h, v) in TalkStations) stations[h] = v.Name;
        foreach (var (k, n) in ViewObjects) stations[Joaat.Hash(k)] = n;

        var probe = new List<uint>();
        var d = game.Get(Joaat.Hash("radio_flash_fm"));
        if (!d.IsEmpty)
        {
            for (int k = 0; k < U32(d, 60); k++)
            {
                var lst = game.Follow(U32(d, 64 + 12 * k));
                if (lst.IsEmpty || lst[0] != TypeTrackList) continue;
                for (int i = 0; i < U32(lst, 72); i++)
                {
                    var tr = game.Follow(U32(lst, 76 + 4 * i));
                    if (!tr.IsEmpty && tr[0] == TypeTrack)
                    {
                        var h = game.HashAt(U32(tr, 12));
                        if (h is not null) probe.Add(h.Value);
                    }
                }
            }
        }

        var sounds = metas.MaxBy(m => probe.Count(h => m.Index.ContainsKey(h)))!;
        var outp = new Dictionary<string, List<GameTrack>>();
        foreach (var (h, name) in stations)
        {
            var sd = game.Get(h);
            if (sd.IsEmpty || sd[0] != TypeStation) continue;
            var seen = new HashSet<uint>();
            for (int k = 0; k < U32(sd, 60); k++)
            {
                var found = new List<GameTrack>();
                Tracks(game, sounds, U32(sd, 64 + 12 * k), false, seen, found);
                if (!outp.TryGetValue(name, out var lst)) { lst = []; outp[name] = lst; }
                lst.AddRange(found);
            }
        }

        foreach (var (name, waves) in ParsePodcasts(fileBlobs))
        {
            outp[name] = waves.Select((w, i) => new GameTrack(w, name, [(i + 1).ToString()], false, "podcast")).ToList();
        }

        foreach (var (key, name) in ViewLists)
        {
            var tracks = new List<List<(uint, uint)>>();
            ClubTracks(game, sounds, Joaat.Hash($"core.radiostation.{key}_music"), new HashSet<uint>(), tracks);
            foreach (var layers in tracks)
            {
                foreach (var wave in layers)
                {
                    if (!outp.TryGetValue(name, out var lst)) { lst = []; outp[name] = lst; }
                    lst.Add(new GameTrack(wave, string.Empty, [], true, key != "haitian_mixtape" ? "set" : "music"));
                }
            }
        }
        return outp;
    }

    /// <summary>
    /// Python <c>parse_news(files)</c>: (bank hash, stream hash) of the news bulletins —
    /// track lists that belong to no station.
    /// </summary>
    public static List<(uint BankHash, uint StreamHash)> ParseNews(IEnumerable<byte[]> files)
    {
        var fileBlobs = files as List<byte[]> ?? [.. files];
        var (game, metas) = GameFile(fileBlobs);
        if (game is null) return [];
        var lists = new List<uint>();
        foreach (var h in game.Index.Keys)
        {
            var d = game.Get(h);
            if (d.Length >= 76 && d[0] == TypeTrackList && game.HashAt(U32(d, 8)) == NewsCategory)
            {
                lists.Add(h);
            }
        }

        var heard = new List<uint?>();
        var seen = new HashSet<uint>();
        foreach (var h in lists.OrderBy(x => x))
        {
            WalkWaves(game, h, seen, heard);
        }
        if (heard.Count == 0) return [];
        var sounds = metas.MaxBy(m => heard.Count(h => h is not null && m.Index.ContainsKey(h.Value)))!;
        var waves = new List<(uint, uint)>();
        var added = new HashSet<(uint, uint)>();
        foreach (var h in heard)
        {
            var w = h is null ? null : Wave(sounds, h.Value);
            if (w is not null && added.Add(w.Value)) waves.Add(w.Value);
        }
        return waves;
    }

    /// <summary>
    /// Python <c>parse_places(files)</c>: station objects that are no radio station —
    /// (object hash, name or "", (bank hash, stream hash) of the recordings the radio never plays).
    /// Named objects come first.
    /// </summary>
    public static List<(uint ObjectHash, string Name, List<(uint BankHash, uint StreamHash)> Waves)> ParsePlaces(IEnumerable<byte[]> files)
    {
        var fileBlobs = files as List<byte[]> ?? [.. files];
        var (game, metas) = GameFile(fileBlobs);
        if (game is null) return [];
        var radio = new HashSet<uint>(MusicStations.Keys);
        foreach (var h in TalkStations.Keys) radio.Add(h);
        foreach (var (k, _) in ViewObjects) radio.Add(Joaat.Hash(k));
        foreach (var (k, _) in VenuePlaylists) radio.Add(Joaat.Hash(k));

        var objects = new Dictionary<uint, List<uint?>>();
        var heard = new List<uint?>();
        foreach (var h in game.Index.Keys)
        {
            var d = game.Get(h);
            if (d.Length < 64 || d[0] != TypeStation) continue;
            var soundHashes = new List<uint?>();
            var todo = new Stack<uint?>();
            for (int k = (int)Math.Min(U32(d, 60), (uint)((d.Length - 64) / 12)) - 1; k >= 0; k--)
            {
                todo.Push(game.HashAt(U32(d, 64 + 12 * k)));
            }
            var seen = new HashSet<uint>();
            while (todo.Count > 0)
            {
                var x = todo.Pop();
                if (x is null) continue;
                var o = game.Get(x.Value);
                if (o.IsEmpty || !seen.Add(x.Value)) continue;
                if (o[0] == TypeTrack && o.Length >= 16)
                {
                    soundHashes.Add(game.HashAt(U32(o, 12)));
                }
                else if (o[0] == TypeListOfLists)
                {
                    for (int k = (int)U32(o, 8) - 1; k >= 0; k--)
                    {
                        todo.Push(game.HashAt(U32(o, 12 + 4 * k)));
                    }
                }
                else if (o[0] == TypeTrackList)
                {
                    for (int k = (int)U32(o, 72) - 1; k >= 0; k--)
                    {
                        todo.Push(game.HashAt(U32(o, 76 + 4 * k)));
                    }
                    if (U32(o, 68) != MetaFile.NoneRef) todo.Push(game.HashAt(U32(o, 68)));
                }
            }
            objects[h] = soundHashes;
            heard.AddRange(soundHashes);
        }
        if (heard.Count == 0) return [];
        var heardSet = new HashSet<uint>(heard.Where(h => h is not null).Select(h => h!.Value));
        var sounds = metas.MaxBy(m => heardSet.Count(h => m.Index.ContainsKey(h)))!;
        var waves = objects.ToDictionary(kv => kv.Key, kv => kv.Value.Select(x => x is null ? ((uint, uint)?)null : Wave(sounds, x.Value)).Where(w => w is not null).Select(w => w!.Value).ToList());
        var played = new HashSet<(uint, uint)>();
        foreach (var h in radio)
        {
            if (waves.TryGetValue(h, out var ws))
            {
                foreach (var w in ws) played.Add(w);
            }
        }
        foreach (var tracks in Catalog(fileBlobs).Values)
        {
            foreach (var t in tracks) played.Add(t.Wave);
        }
        foreach (var w in ParseNews(fileBlobs)) played.Add(w);

        var outp = new List<(uint, string, List<(uint, uint)>)>();
        foreach (var h in waves.Keys.Where(h => !radio.Contains(h)).OrderBy(h => PlaceNames.ContainsKey(h) ? 0 : 1).ThenBy(h => h))
        {
            var own = waves[h].Distinct().Where(w => !played.Contains(w)).ToList();
            if (own.Count > 0) outp.Add((h, PlaceNames.TryGetValue(h, out var nm) ? nm : string.Empty, own));
        }
        return outp;
    }
}