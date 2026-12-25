using System.Buffers.Binary;
using System.Text;
using Awc.Plugin.Rage.Config;
using Awc.Core.Games;
using Awc.Plugin.Rage.Containers;
using Awc.Plugin.Rage.Hashing;
using Awc.Plugin.Rage.Metadata;
using Awc.Core.Storage;
using Awc.Plugin.Rage.Textures;
using Awc.Core;

namespace Awc.Plugin.Rage.GameData;

public sealed record GameDataTrack(
    (uint BankHash, uint StreamHash) Wave,
    string Title,
    List<string> Artists,
    bool IsMusic,
    string Kind);

public sealed record MenuMusicEntry(string Where, string Title, string Artist, uint[] StreamIds);

/// <summary>
/// Full 1:1 port of <c>extractor/awc_gamedata.py</c>: parses stations, clubs, venues, podcasts,
/// jukeboxes, news, places, programme transition rules, and builds complete <see cref="RadioIndexDocument"/>
/// components directly from <c>audio.rpf</c> with zero external dependencies.
/// </summary>
public static class GameDataCatalog
{
    public const uint NoneRef = 0xFFFFFFFF;
    public const byte TypeListOfLists = 2;
    public const byte TypeWeighted = 3;
    public const byte TypeArtist = 7;
    public const byte TypeTitle = 12;
    public const byte TypeTrack = 15;
    public const byte TypeStation = 16;
    public const byte TypeTrackList = 17;
    public const byte TypeMix = 22;
    public const byte TypeMixByNext = 23;
    public const byte TypeRoot = 30;
    public const byte TypeRules = 31;
    public const byte FactorBranch = 5;
    public const byte FactorConst = 33;
    public const byte FactorCount = 35;
    public const byte FactorSince = 36;
    public const byte FactorConst2 = 38;
    public const byte FactorHour = 39;
    public const byte FactorChoice = 49;
    public const byte FactorVariable = 197;
    public const byte CurvePoints = 4;
    public const byte CurveTable = 6;

    public const uint MusicCategoryHash = 0x2BE42A81;
    public static readonly uint NewsCategoryHash = Joaat.Hash("radio_track_category_news");
    public const double AdMinSeconds = 3.0;
    public const double SongMinSeconds = 45.0;
    public const double JingleMinSeconds = 2.0;
    public const double JingleMaxSeconds = 25.0;

    private static readonly HashSet<uint> EqualPowerHashes =
    [
        Joaat.Hash("equal_power_rise"),
        Joaat.Hash("equal_power_fall"),
    ];

    public static readonly Dictionary<uint, string> Categories = BuildCategories();
    public static readonly Dictionary<uint, string> MusicStations = BuildMusicStations();
    public static readonly Dictionary<uint, (string Name, string Prefix, Dictionary<string, string> Shows)> TalkStations = BuildTalkStations();
    public static readonly Dictionary<uint, string> PlaceNames = BuildPlaceNames();

    public static readonly (string Key, string Name, string Dj)[] ClubSets =
    [
        ("club_joh_bodega", "Jack of Hearts", "Bodega The DJ"),
        ("club_vyb_stevie_j", "VYB", "DJ Stevie J"),
        ("dj_mixes_the_vault", "The Vault (Club)", ""),
    ];

    public static readonly (string Key, string Name)[] VenuePlaylists =
    [
        ("radio_mudclub", "Thrillbilly Mud Club"),
    ];

    public static readonly HashSet<uint> ClubMainLayers =
    [
        0x0582DFAC, 0x0DBFCE2A, 0x16B32680, 0x01AE6157, 0x1D7CA6CC,
    ];

    public static readonly (string Key, string Name)[] Jukeboxes =
    [
        ("rusty_anchor_jukebox", "Rusty Anchor Jukebox"),
    ];

    public static readonly MenuMusicEntry[] MenuMusic =
    [
        new("Main menu", "Welcome to Leonida", "Overmono", [0x0424C938, 0x0CC8DA81, 0x1A96F61D, 0x1FC6007C, 0x1F093F02, 0x1D5BDD88, 0x0C0A652D, 0x07D97F8C]),
        new("Loading screens", "Banshee", "Overmono", [0x1F43EB8A]),
        new("Loading screens", "Eighty Eight Comet", "Overmono", [0x0CE4A454]),
        new("Loading screens", "Granforma", "Overmono", [0x1F314691]),
        new("Loading screens", "Windsor Drop", "Overmono", [0x0F89E4A7]),
    ];

    public static readonly (string Key, string Name)[] Podcasts =
    [
        ("drunk_kings", "Drunk Kings"),
        ("final_act", "Final Act"),
        ("fmm", "Fuck Marry Murder"),
        ("safetrap", "The Safe Trap"),
        ("vice_city_true_stories", "Vice City True Stories"),
    ];

    public static readonly (string Key, string Name)[] ViewObjects =
    [
        ("radio_on_u", "Radio On-U"),
        ("radio_wwfm", "Worldwide FM"),
        ("radio_the_vault", "The Vault Radio"),
        ("radio_mudclub", "Thrillbilly Mud Club"),
    ];

    public static readonly (string Key, string Name)[] ViewLists =
    [
        ("club_joh_bodega", "Jack of Hearts"),
        ("club_joh_tracks", "Jack of Hearts"),
        ("club_vyb_stevie_j", "VYB"),
        ("dj_mixes_the_vault", "The Vault (Club)"),
        ("haitian_mixtape", "The Sniper Of La Perle"),
    ];

    private static readonly HashSet<string> CoreSongCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "music", "music_night", "music_night2", "music_dj2",
    };

    private static readonly HashSet<string> CoreTalkCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "talk", "talk_night", "showintro", "showintro_night", "showoutro_night", "segment",
    };

    private static Dictionary<uint, string> BuildCategories()
    {
        string[] names =
        [
            "music", "advert", "ident", "dj_banter", "dj_banter_night", "dj_banter_to_ads",
            "dj_banter_from_ads", "dj_banter_from_news", "dj_banter_story", "music_bed",
            "music_night", "music_dj2", "music_b", "showintro", "showintro_night", "showintro_dj2",
            "showoutro", "showoutro_night", "showoutro_dj2", "ident_night", "ident_b",
            "talk", "talk_night", "news",
        ];
        var d = new Dictionary<uint, string>();
        foreach (string n in names) d[Joaat.Hash("radio_track_category_" + n)] = n;
        d[0xF8BF94E8] = "segment";
        d[0x20E2BCB0] = "segment";
        d[0x35224942] = "music_night2";
        return d;
    }

    private static Dictionary<uint, string> BuildMusicStations()
    {
        (string Key, string Name)[] list =
        [
            ("radio_circoloco", "Circoloco Records Radio"),
            ("radio_cocoteo_fm", "Cocoteo FM"),
            ("radio_dirty_south_classics", "Dirty South Classics"),
            ("radio_emotion", "Emotion 98.3"),
            ("radio_flash_fm", "Flash FM"),
            ("radio_honey_fm", "Honey FM"),
            ("radio_kaleidoscope_fm", "Kaleidoscope FM"),
            ("radio_la_ola", "Radio La Ola"),
            ("radio_leonida_jazz_radio", "Leonida Jazz Radio"),
            ("radio_stockyard_fm", "Stockyard FM"),
            ("radio_symphony_fm", "Symphony FM"),
            ("radio_the_chamber", "The Chamber 106.6"),
            ("radio_v_rock", "V-Rock"),
            ("radio_vcrr", "Vice City Rap Radio"),
            ("radio_vice_city_fm", "Vice City FM"),
        ];
        var d = new Dictionary<uint, string>();
        foreach (var (k, v) in list) d[Joaat.Hash(k)] = v;
        d[0xF3992334] = "Afrobank FM";
        d[0xF2082835] = "Back Country Radio";
        d[0xBD3EE99F] = "Gloriana Blues Radio";
        d[0xD62AB46E] = "Worldwide FM";
        return d;
    }

    private static Dictionary<uint, (string Name, string Prefix, Dictionary<string, string> Shows)> BuildTalkStations() => new()
    {
        [Joaat.Hash("radio_wktt")] = ("WKTT Talk Radio", "wktt", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["bastion"] = "The Richard Bastion Show",
            ["hitthebricks"] = "Hit the Bricks",
        }),
        [Joaat.Hash("radio_the_wipe")] = ("The Wipe Talk Radio", "thewipe", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["askdrnita"] = "Ask Dr. Nita",
            ["elotrolado"] = "El Otro Lado",
            ["shegotassets"] = "She Got Assets",
        }),
    };

    private static Dictionary<uint, string> BuildPlaceNames()
    {
        (string Key, string Name)[] list =
        [
            ("muzak", "Muzak"), ("muzak_backbeat", "Muzak Backbeat"), ("muzak_country", "Muzak Country"),
            ("muzak_latin_classic", "Muzak Latin Classic"), ("muzak_latin_modern", "Muzak Latin Modern"),
            ("muzak_soft_rock", "Muzak Soft Rock"), ("hotel_lobby_generic", "Hotel Lobby"), ("minigolf", "Minigolf"),
            ("cellerica", "Cellerica"), ("clb_evi_dungeon", "Club EVI Dungeon"), ("kolt", "Kolt"), ("vcrr", "VCRR"),
        ];
        var d = new Dictionary<uint, string>();
        foreach (var (k, v) in list) d[Joaat.Hash("hidden_radio_" + k)] = v;
        d[0xC74B75F4] = "Bear Collector";
        return d;
    }

    private static uint U32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(o, 4));
    private static int I32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadInt32LittleEndian(d.Slice(o, 4));
    private static float F32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadSingleLittleEndian(d.Slice(o, 4));

    private static (List<MetaFile> Metas, MetaFile? Game) GetGameFile(IReadOnlyList<byte[]> configFiles)
    {
        var metas = new List<MetaFile>();
        foreach (var data in configFiles)
        {
            try { metas.Add(new MetaFile(data)); }
            catch { /* non-meta config block */ }
        }
        uint flashHash = Joaat.Hash("radio_flash_fm");
        var game = metas.FirstOrDefault(m =>
        {
            var obj = m.GetBytes(flashHash);
            return obj is { Length: > 0 } && obj[0] == TypeStation;
        });
        return (metas, game);
    }

    private static MetaFile? PickSoundFile(IReadOnlyList<MetaFile> metas, IEnumerable<uint?> probeHashes)
    {
        var probe = probeHashes.Where(h => h.HasValue).Select(h => h!.Value).Distinct().ToList();
        if (probe.Count == 0 || metas.Count == 0) return null;
        return metas.MaxBy(m => probe.Count(h => m.Index.ContainsKey(h)));
    }

    private static List<(uint Bank, uint Stream)> ResolveLayers(MetaFile sounds, uint nameHash)
    {
        var d = sounds.GetBytes(nameHash);
        if (d is null || d.Length < 2 || d[0] != MetaFile.SoundWrapper) return [];
        for (int count = 8; count >= 1; count--)
        {
            int p = d.Length - 1 - 4 * count;
            if (p < 1 || d[p] != count) continue;
            bool refsValid = true;
            for (int i = 0; i < count; i++)
            {
                if (U32(d, p + 1 + 4 * i) >= sounds.Refs.Count) { refsValid = false; break; }
            }
            if (!refsValid) continue;

            var layers = new List<(uint, uint)>(count);
            for (int i = 0; i < count; i++)
            {
                var s = sounds.FollowBytes(U32(d, p + 1 + 4 * i));
                if (s is null || s.Length < 11 || s[0] != MetaFile.SoundSimple) break;
                for (int n = 8; n >= 0; n--)
                {
                    int q = s.Length - 1 - 4 * n;
                    if (q >= 10 && s[q] == n)
                    {
                        bool ok = true;
                        for (int k = 0; k < n; k++)
                        {
                            if (U32(s, q + 1 + 4 * k) >= sounds.Refs.Count) { ok = false; break; }
                        }
                        if (ok)
                        {
                            layers.Add((U32(s, q - 10), U32(s, q - 6)));
                            break;
                        }
                    }
                }
            }
            if (layers.Count == count) return layers;
        }
        return [];
    }

    private static void WalkTracks(
        MetaFile game,
        MetaFile sounds,
        uint refIdx,
        bool isMusic,
        HashSet<uint> seen,
        List<GameDataTrack> output,
        string kind = "")
    {
        uint? h = game.HashAt(refIdx);
        var d = h.HasValue ? game.GetBytes(h.Value) : null;
        if (d is null || d.Length == 0 || !seen.Add(h!.Value)) return;

        if (d[0] == TypeTrack && d.Length >= 16)
        {
            uint? soundHash = game.HashAt(U32(d, 12));
            if (soundHash.HasValue)
            {
                var wave = sounds.ResolveWave(soundHash.Value);
                if (wave.HasValue)
                {
                    var (title, artists) = game.ResolveTitle(d.Length >= 20 ? U32(d, 16) : NoneRef);
                    output.Add(new GameDataTrack(wave.Value, title, artists, isMusic, kind));
                }
            }
        }
        else if (d[0] == TypeListOfLists && d.Length >= 12)
        {
            int n = (int)Math.Min(U32(d, 8), (uint)((d.Length - 12) / 4));
            for (int k = 0; k < n; k++)
                WalkTracks(game, sounds, U32(d, 12 + 4 * k), isMusic, seen, output, kind);
        }
        else if (d[0] == TypeTrackList && d.Length >= 76)
        {
            uint? catHash = game.HashAt(U32(d, 8));
            if (catHash.HasValue)
                kind = Categories.TryGetValue(catHash.Value, out string? catName) ? catName : $"{catHash.Value:X8}";
            uint subRef = U32(d, 68);
            if (subRef != NoneRef)
                WalkTracks(game, sounds, subRef, isMusic, seen, output, kind);
            int n = (int)Math.Min(U32(d, 72), (uint)((d.Length - 76) / 4));
            for (int k = 0; k < n; k++)
                WalkTracks(game, sounds, U32(d, 76 + 4 * k), isMusic, seen, output, kind);
        }
    }

    private static void WalkClubTracks(
        MetaFile game,
        MetaFile sounds,
        uint? nameHash,
        HashSet<uint> seen,
        List<List<(uint Bank, uint Stream)>> output)
    {
        if (!nameHash.HasValue) return;
        var d = game.GetBytes(nameHash.Value);
        if (d is null || d.Length == 0 || !seen.Add(nameHash.Value)) return;

        if (d[0] == TypeTrack && d.Length >= 16)
        {
            uint? sh = game.HashAt(U32(d, 12));
            if (sh.HasValue)
            {
                var layers = ResolveLayers(sounds, sh.Value);
                if (layers.Count > 0) output.Add(layers);
            }
        }
        else if (d[0] == TypeListOfLists && d.Length >= 12)
        {
            int n = (int)Math.Min(U32(d, 8), (uint)((d.Length - 12) / 4));
            for (int k = 0; k < n; k++)
                WalkClubTracks(game, sounds, game.HashAt(U32(d, 12 + 4 * k)), seen, output);
        }
        else if (d[0] == TypeTrackList && d.Length >= 76)
        {
            uint subRef = U32(d, 68);
            if (subRef != NoneRef)
                WalkClubTracks(game, sounds, game.HashAt(subRef), seen, output);
            int n = (int)Math.Min(U32(d, 72), (uint)((d.Length - 76) / 4));
            for (int k = 0; k < n; k++)
                WalkClubTracks(game, sounds, game.HashAt(U32(d, 76 + 4 * k)), seen, output);
        }
    }

    public static Dictionary<uint, List<List<GameDataTrack>>> ParseStations(IReadOnlyList<byte[]> configFiles)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        var allHashes = MusicStations.Keys.Concat(TalkStations.Keys).ToList();
        var probe = new List<uint?>();
        foreach (uint h in allHashes)
        {
            var d = game.GetBytes(h);
            if (d is null || d.Length < 64) continue;
            int count = (int)Math.Min(U32(d, 60), (uint)((d.Length - 64) / 12));
            for (int k = 0; k < count; k++)
            {
                var lst = game.FollowBytes(U32(d, 64 + 12 * k));
                if (lst is { Length: >= 76 } && lst[0] == TypeTrackList)
                {
                    int tc = (int)Math.Min(U32(lst, 72), (uint)((lst.Length - 76) / 4));
                    for (int i = 0; i < tc; i++)
                    {
                        var tr = game.FollowBytes(U32(lst, 76 + 4 * i));
                        if (tr is { Length: >= 16 } && tr[0] == TypeTrack)
                            probe.Add(game.HashAt(U32(tr, 12)));
                    }
                }
            }
            if (probe.Count > 200) break;
        }

        var sounds = PickSoundFile(metas, probe);
        if (sounds is null) return [];

        var result = new Dictionary<uint, List<List<GameDataTrack>>>();
        foreach (uint h in allHashes)
        {
            var d = game.GetBytes(h);
            if (d is null || d.Length < 64 || d[0] != TypeStation) continue;
            var lists = new List<List<GameDataTrack>>();
            int count = (int)Math.Min(U32(d, 60), (uint)((d.Length - 64) / 12));
            for (int k = 0; k < count; k++)
            {
                uint refIdx = U32(d, 64 + 12 * k);
                var lst = game.FollowBytes(refIdx);
                if (lst is null || lst.Length < 12 || lst[0] != TypeTrackList) continue;
                var found = new List<GameDataTrack>();
                bool isMusic = game.HashAt(U32(lst, 8)) == MusicCategoryHash;
                WalkTracks(game, sounds, refIdx, isMusic, [], found);
                lists.Add(found);
            }
            result[h] = lists;
        }
        return result;
    }

    public static Dictionary<string, List<(uint Bank, uint Stream)>> ParseListWaves(
        IReadOnlyList<byte[]> configFiles,
        IEnumerable<(string ListName, string DisplayName)> lists)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        void Walk(uint? nameHash, HashSet<uint> seen, List<uint?> outHashes)
        {
            if (!nameHash.HasValue) return;
            var d = game.GetBytes(nameHash.Value);
            if (d is null || d.Length == 0 || !seen.Add(nameHash.Value)) return;
            if (d[0] == TypeTrack && d.Length >= 16)
                outHashes.Add(game.HashAt(U32(d, 12)));
            else if (d[0] == TypeListOfLists && d.Length >= 12)
            {
                int n = (int)Math.Min(U32(d, 8), (uint)((d.Length - 12) / 4));
                for (int k = 0; k < n; k++) Walk(game.HashAt(U32(d, 12 + 4 * k)), seen, outHashes);
            }
            else if (d[0] == TypeTrackList && d.Length >= 76)
            {
                if (U32(d, 68) != NoneRef) Walk(game.HashAt(U32(d, 68)), seen, outHashes);
                int n = (int)Math.Min(U32(d, 72), (uint)((d.Length - 76) / 4));
                for (int k = 0; k < n; k++) Walk(game.HashAt(U32(d, 76 + 4 * k)), seen, outHashes);
            }
        }

        var found = new Dictionary<string, List<uint?>>(StringComparer.Ordinal);
        foreach (var (listName, displayName) in lists)
        {
            if (!found.TryGetValue(displayName, out var bucket)) found[displayName] = bucket = [];
            Walk(Joaat.Hash(listName), [], bucket);
        }

        var sounds = PickSoundFile(metas, found.Values.SelectMany(x => x));
        if (sounds is null) return [];

        var result = new Dictionary<string, List<(uint, uint)>>(StringComparer.Ordinal);
        foreach (var (name, hashes) in found)
        {
            var waves = new List<(uint, uint)>();
            foreach (var h in hashes)
            {
                if (h.HasValue && sounds.ResolveWave(h.Value) is { } w)
                    waves.Add(w);
            }
            if (waves.Count > 0) result[name] = waves;
        }
        return result;
    }

    public static Dictionary<string, List<(uint Bank, uint Stream)>> ParsePodcasts(IReadOnlyList<byte[]> configFiles) =>
        ParseListWaves(configFiles, Podcasts.Select(p => ($"core.radiostation.podcast_{p.Key}_talk", p.Name)));

    public static Dictionary<string, List<(uint Bank, uint Stream)>> ParseJukeboxes(IReadOnlyList<byte[]> configFiles) =>
        ParseListWaves(configFiles, Jukeboxes.Select(j => ($"core.radiostation.{j.Key}_music", j.Name)));

    public static List<(uint Bank, uint Stream)> ParseNews(IReadOnlyList<byte[]> configFiles)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        var newsLists = new List<uint>();
        foreach (uint h in game.Index.Keys)
        {
            var d = game.GetBytes(h);
            if (d is { Length: >= 76 } && d[0] == TypeTrackList && game.HashAt(U32(d, 8)) == NewsCategoryHash)
                newsLists.Add(h);
        }
        newsLists.Sort();

        var heard = new List<uint?>();
        var seen = new HashSet<uint>();
        void Walk(uint? nh)
        {
            if (!nh.HasValue) return;
            var d = game.GetBytes(nh.Value);
            if (d is null || d.Length == 0 || !seen.Add(nh.Value)) return;
            if (d[0] == TypeTrack && d.Length >= 16) heard.Add(game.HashAt(U32(d, 12)));
            else if (d[0] == TypeListOfLists && d.Length >= 12)
            {
                int n = (int)Math.Min(U32(d, 8), (uint)((d.Length - 12) / 4));
                for (int k = 0; k < n; k++) Walk(game.HashAt(U32(d, 12 + 4 * k)));
            }
            else if (d[0] == TypeTrackList && d.Length >= 76)
            {
                if (U32(d, 68) != NoneRef) Walk(game.HashAt(U32(d, 68)));
                int n = (int)Math.Min(U32(d, 72), (uint)((d.Length - 76) / 4));
                for (int k = 0; k < n; k++) Walk(game.HashAt(U32(d, 76 + 4 * k)));
            }
        }
        foreach (uint h in newsLists) Walk(h);

        var sounds = PickSoundFile(metas, heard);
        if (sounds is null) return [];
        var unique = new HashSet<(uint, uint)>();
        var waves = new List<(uint, uint)>();
        foreach (var h in heard)
        {
            if (h.HasValue && sounds.ResolveWave(h.Value) is { } w && unique.Add(w))
                waves.Add(w);
        }
        return waves;
    }

    public static List<(uint ObjectHash, string Name, List<(uint Bank, uint Stream)> Waves)> ParsePlaces(IReadOnlyList<byte[]> configFiles)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        var radio = new HashSet<uint>(MusicStations.Keys);
        foreach (uint h in TalkStations.Keys) radio.Add(h);
        foreach (var (k, _) in ViewObjects) radio.Add(Joaat.Hash(k));
        foreach (var (k, _) in VenuePlaylists) radio.Add(Joaat.Hash(k));

        var objects = new Dictionary<uint, List<uint?>>();
        var allHeard = new List<uint?>();
        foreach (uint h in game.Index.Keys)
        {
            var d = game.GetBytes(h);
            if (d is null || d.Length < 64 || d[0] != TypeStation) continue;
            var soundHashes = new List<uint?>();
            var seen = new HashSet<uint>();
            var todo = new Stack<uint?>();
            int sc = (int)Math.Min(U32(d, 60), (uint)((d.Length - 64) / 12));
            for (int k = sc - 1; k >= 0; k--) todo.Push(game.HashAt(U32(d, 64 + 12 * k)));
            while (todo.Count > 0)
            {
                uint? x = todo.Pop();
                if (!x.HasValue || !seen.Add(x.Value)) continue;
                var o = game.GetBytes(x.Value);
                if (o is null || o.Length == 0) continue;
                if (o[0] == TypeTrack && o.Length >= 16) soundHashes.Add(game.HashAt(U32(o, 12)));
                else if (o[0] == TypeListOfLists && o.Length >= 12)
                {
                    int n = (int)Math.Min(U32(o, 8), (uint)((o.Length - 12) / 4));
                    for (int k = n - 1; k >= 0; k--) todo.Push(game.HashAt(U32(o, 12 + 4 * k)));
                }
                else if (o[0] == TypeTrackList && o.Length >= 76)
                {
                    int n = (int)Math.Min(U32(o, 72), (uint)((o.Length - 76) / 4));
                    for (int k = n - 1; k >= 0; k--) todo.Push(game.HashAt(U32(o, 76 + 4 * k)));
                    if (U32(o, 68) != NoneRef) todo.Push(game.HashAt(U32(o, 68)));
                }
            }
            objects[h] = soundHashes;
            allHeard.AddRange(soundHashes);
        }

        var sounds = PickSoundFile(metas, allHeard);
        if (sounds is null) return [];

        var wavesByObj = new Dictionary<uint, List<(uint, uint)>>();
        foreach (var (h, xs) in objects)
        {
            var wl = new List<(uint, uint)>();
            foreach (var x in xs)
            {
                if (x.HasValue && sounds.ResolveWave(x.Value) is { } w) wl.Add(w);
            }
            wavesByObj[h] = wl;
        }

        var played = new HashSet<(uint, uint)>();
        foreach (uint rh in radio)
        {
            if (wavesByObj.TryGetValue(rh, out var wl))
                foreach (var w in wl) played.Add(w);
        }
        foreach (var w in ParseNews(configFiles)) played.Add(w);
        foreach (var tracks in BuildCatalog(configFiles).Values)
            foreach (var t in tracks) played.Add(t.Wave);

        var result = new List<(uint, string, List<(uint, uint)>)>();
        foreach (uint h in wavesByObj.Keys.Where(h => !radio.Contains(h)).OrderBy(h => !PlaceNames.ContainsKey(h)).ThenBy(h => h))
        {
            var own = wavesByObj[h].Distinct().Where(w => !played.Contains(w)).ToList();
            if (own.Count > 0)
            {
                result.Add((h, PlaceNames.GetValueOrDefault(h, string.Empty), own));
            }
        }
        return result;
    }

    /// <summary>
    /// Python <c>parse_venues(files)</c>: <c>{station name: [GameDataTrack, ...]}</c> for the venues of
    /// <see cref="VenuePlaylists"/> (shops, lobbies, the mud club) — recordings the radio never plays as a station.
    /// </summary>
    public static Dictionary<string, List<GameDataTrack>> ParseVenues(IReadOnlyList<byte[]> configFiles)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        var wanted = new Dictionary<string, List<uint>>(StringComparer.Ordinal);
        foreach (var (key, name) in VenuePlaylists)
        {
            var d = game.GetBytes(Joaat.Hash(key));
            if (d is null || d.Length < 64 || d[0] != TypeStation) continue;
            var refs = new List<uint>();
            int sc = (int)Math.Min(U32(d, 60), (uint)((d.Length - 64) / 12));
            for (int k = 0; k < sc; k++) refs.Add(U32(d, 64 + 12 * k));
            wanted[name] = refs;
        }

        var probe = new List<uint?>();
        foreach (var refs in wanted.Values)
        {
            foreach (uint r in refs)
            {
                var lst = game.FollowBytes(r);
                if (lst is not { Length: >= 76 } || lst[0] != TypeTrackList) continue;
                int tc = (int)Math.Min(U32(lst, 72), (uint)((lst.Length - 76) / 4));
                for (int i = 0; i < tc; i++)
                {
                    var tr = game.FollowBytes(U32(lst, 76 + 4 * i));
                    if (tr is { Length: >= 16 } && tr[0] == TypeTrack)
                        probe.Add(game.HashAt(U32(tr, 12)));
                }
            }
        }

        var sounds = PickSoundFile(metas, probe);
        if (sounds is null) return [];

        var result = new Dictionary<string, List<GameDataTrack>>(StringComparer.Ordinal);
        foreach (var (name, refs) in wanted)
        {
            var found = new List<GameDataTrack>();
            var seen = new HashSet<uint>();
            foreach (uint r in refs) WalkTracks(game, sounds, r, true, seen, found);
            if (found.Count > 0) result[name] = found;
        }
        return result;
    }

    /// <summary>
    /// Python <c>parse_clubs(files)</c>: <c>{station name: (resident DJ, [[layer, ...] per track of the set])}</c>
    /// for the venues of <see cref="ClubSets"/>. Each entry is one DJ set in its order, the layers sounding together.
    /// </summary>
    public static Dictionary<string, (string Dj, List<List<(uint Bank, uint Stream)>> Tracks)> ParseClubs(
        IReadOnlyList<byte[]> configFiles)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        var lists = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var (key, name, _) in ClubSets) lists[name] = Joaat.Hash($"core.radiostation.{key}_music");

        // Which file holds the sounds? The one that knows the sounds of the club tracks.
        var probe = new List<uint?>();
        foreach (uint h in lists.Values)
        {
            var seen = new HashSet<uint>();
            var todo = new Stack<uint?>();
            todo.Push(h);
            while (todo.Count > 0)
            {
                if (todo.Pop() is not uint x || !seen.Add(x)) continue;
                var d = game.GetBytes(x);
                if (d is null || d.Length == 0) continue;
                if (d[0] == TypeTrack && d.Length >= 16) probe.Add(game.HashAt(U32(d, 12)));
                else if (d[0] == TypeListOfLists && d.Length >= 12)
                {
                    int n = (int)Math.Min(U32(d, 8), (uint)((d.Length - 12) / 4));
                    for (int k = 0; k < n; k++) todo.Push(game.HashAt(U32(d, 12 + 4 * k)));
                }
                else if (d[0] == TypeTrackList && d.Length >= 76)
                {
                    int n = (int)Math.Min(U32(d, 72), (uint)((d.Length - 76) / 4));
                    for (int k = 0; k < n; k++) todo.Push(game.HashAt(U32(d, 76 + 4 * k)));
                    if (U32(d, 68) != NoneRef) todo.Push(game.HashAt(U32(d, 68)));
                }
            }
        }

        var sounds = PickSoundFile(metas, probe);
        if (sounds is null) return [];

        var result = new Dictionary<string, (string Dj, List<List<(uint, uint)>> Tracks)>(StringComparer.Ordinal);
        foreach (var (_, name, dj) in ClubSets)
        {
            var tracks = new List<List<(uint, uint)>>();
            WalkClubTracks(game, sounds, lists[name], [], tracks);
            if (tracks.Count > 0) result[name] = (dj, tracks);
        }
        return result;
    }

    public static Dictionary<string, List<GameDataTrack>> BuildCatalog(IReadOnlyList<byte[]> configFiles)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        var stations = new Dictionary<uint, string>(MusicStations);
        foreach (var (h, v) in TalkStations) stations[h] = v.Name;
        foreach (var (k, n) in ViewObjects) stations[Joaat.Hash(k)] = n;

        var probe = new List<uint?>();
        var flash = game.GetBytes(Joaat.Hash("radio_flash_fm"));
        if (flash is { Length: >= 64 })
        {
            int count = (int)Math.Min(U32(flash, 60), (uint)((flash.Length - 64) / 12));
            for (int k = 0; k < count; k++)
            {
                var lst = game.FollowBytes(U32(flash, 64 + 12 * k));
                if (lst is { Length: >= 76 } && lst[0] == TypeTrackList)
                {
                    int tc = (int)Math.Min(U32(lst, 72), (uint)((lst.Length - 76) / 4));
                    for (int i = 0; i < tc; i++)
                    {
                        var tr = game.FollowBytes(U32(lst, 76 + 4 * i));
                        if (tr is { Length: >= 16 } && tr[0] == TypeTrack)
                            probe.Add(game.HashAt(U32(tr, 12)));
                    }
                }
            }
        }

        var sounds = PickSoundFile(metas, probe);
        if (sounds is null) return [];

        var result = new Dictionary<string, List<GameDataTrack>>(StringComparer.Ordinal);
        foreach (var (h, name) in stations)
        {
            var d = game.GetBytes(h);
            if (d is null || d.Length < 64 || d[0] != TypeStation) continue;
            var seen = new HashSet<uint>();
            int sc = (int)Math.Min(U32(d, 60), (uint)((d.Length - 64) / 12));
            if (!result.TryGetValue(name, out var bucket)) result[name] = bucket = [];
            for (int k = 0; k < sc; k++)
                WalkTracks(game, sounds, U32(d, 64 + 12 * k), false, seen, bucket);
        }

        foreach (var (name, waves) in ParsePodcasts(configFiles))
        {
            result[name] = waves.Select((w, i) => new GameDataTrack(w, name, [(i + 1).ToString()], false, "podcast")).ToList();
        }

        foreach (var (key, name) in ViewLists)
        {
            var tracks = new List<List<(uint, uint)>>();
            WalkClubTracks(game, sounds, Joaat.Hash($"core.radiostation.{key}_music"), [], tracks);
            if (!result.TryGetValue(name, out var bucket)) result[name] = bucket = [];
            string kind = key != "haitian_mixtape" ? "set" : "music";
            foreach (var layers in tracks)
                foreach (var w in layers)
                    bucket.Add(new GameDataTrack(w, string.Empty, [], true, kind));
        }

        return result;
    }

    public static Dictionary<uint, StationProgrammeRules> ParseRules(IReadOnlyList<byte[]> configFiles)
    {
        var (metas, game) = GetGameFile(configFiles);
        if (game is null) return [];

        var wantedCurves = new HashSet<uint>();
        foreach (uint h in game.Index.Keys)
        {
            var d = game.GetBytes(h);
            if (d is null) continue;
            if (d.Length == 16 && (d[0] == FactorCount || d[0] == FactorSince))
            {
                if (game.HashAt(U32(d, 12)) is { } ch) wantedCurves.Add(ch);
            }
            else if (d.Length == 12 && d[0] == FactorHour)
            {
                if (game.HashAt(U32(d, 8)) is { } ch) wantedCurves.Add(ch);
            }
        }

        Dictionary<uint, byte[]> curves = [];
        int bestHits = 0;
        foreach (var raw in configFiles)
        {
            try
            {
                if (raw.Length < 12 || U32(raw, 8) != MetaFile.Magic) continue;
                var objs = ReadIndexObjectsOnly(raw);
                int hits = wantedCurves.Count(objs.ContainsKey);
                if (hits > bestHits) { bestHits = hits; curves = objs; }
            }
            catch { }
        }

        string CatName(uint refIdx)
        {
            uint? h = game.HashAt(refIdx);
            if (!h.HasValue) return "00000000";
            return Categories.TryGetValue(h.Value, out string? n) ? n : $"{h.Value:X8}";
        }

        RuleCurve? ParseCurve(byte[]? d)
        {
            if (d is null || d.Length < 20 || (d[0] != CurvePoints && d[0] != CurveTable)) return null;
            int n = (int)U32(d, 16);
            int width = d[0] == CurvePoints ? 2 : 1;
            if (n < 1 || n > 256 || 20 + 4 * width * n > d.Length) return null;
            if (width == 2)
            {
                var pts = new List<double[]>(n);
                for (int k = 0; k < n; k++)
                    pts.Add([F32(d, 20 + 8 * k), F32(d, 24 + 8 * k)]);
                return new RuleCurve { Points = pts };
            }
            else
            {
                var tbl = new List<double>(n);
                for (int k = 0; k < n; k++) tbl.Add(F32(d, 20 + 4 * k));
                return new RuleCurve { Table = tbl };
            }
        }

        RuleFactor ParseFactor(uint refIdx, int depth = 0)
        {
            var d = refIdx != NoneRef ? game.FollowBytes(refIdx) : null;
            if (d is null || d.Length == 0 || depth > 8) return new RuleFactor { Kind = "const", ConstantValue = 1.0 };
            byte t = d[0];
            if ((t == FactorCount || t == FactorSince) && d.Length >= 16)
            {
                uint? ch = game.HashAt(U32(d, 12));
                var curve = ch.HasValue && curves.TryGetValue(ch.Value, out var cd) ? ParseCurve(cd) : null;
                return curve is null
                    ? new RuleFactor { Kind = "const", ConstantValue = 1.0 }
                    : new RuleFactor { Kind = t == FactorCount ? "c" : "s", Category = CatName(U32(d, 8)), Curve = curve };
            }
            if (t == FactorHour && d.Length >= 12)
            {
                uint? ch = game.HashAt(U32(d, 8));
                var curve = ch.HasValue && curves.TryGetValue(ch.Value, out var cd) ? ParseCurve(cd) : null;
                return curve is null
                    ? new RuleFactor { Kind = "const", ConstantValue = 1.0 }
                    : new RuleFactor { Kind = "h", Category = string.Empty, Curve = curve };
            }
            if ((t == FactorConst || t == FactorConst2) && d.Length >= 12)
                return new RuleFactor { Kind = "const", ConstantValue = F32(d, 8) };
            if (t == FactorBranch && d.Length >= 20)
                return ParseFactor(U32(d, 16), depth + 1);
            if (t == FactorChoice && d.Length >= 20)
                return new RuleFactor { Kind = "const", ConstantValue = 0.5 * (F32(d, 12) + F32(d, 16)) };
            return new RuleFactor { Kind = "const", ConstantValue = 1.0 };
        }

        List<RuleRow> ParseRows(uint refIdx)
        {
            var d = refIdx != NoneRef ? game.FollowBytes(refIdx) : null;
            var rows = new List<RuleRow>();
            int o = 8;
            while (d is not null && d.Length > 0 && d[0] == TypeRules && o + 8 <= d.Length)
            {
                string follower = CatName(U32(d, o));
                int n = (int)U32(d, o + 4);
                if (n > 16 || o + 8 + 4 * n > d.Length) break;
                var factors = new List<RuleFactor>(n);
                for (int k = 0; k < n; k++) factors.Add(ParseFactor(U32(d, o + 8 + 4 * k)));
                rows.Add(new RuleRow { FollowerCategory = follower, Factors = factors });
                o += 8 + 4 * n;
            }
            return rows;
        }

        List<(double Weight, byte[] Rule)> ParseVariants(uint refIdx, int depth = 0)
        {
            var d = refIdx != NoneRef ? game.FollowBytes(refIdx) : null;
            if (d is null || d.Length == 0 || depth > 4) return [];
            if (d[0] == TypeMix && d.Length >= 40) return [(1.0, d)];
            if (d[0] == TypeWeighted && d.Length >= 8)
            {
                int count = d[7] == 0xFF && d.Length >= 16 ? (int)U32(d, 12) : d[7];
                int baseOff = d[7] == 0xFF ? 16 : 8;
                var found = new List<(double, byte[])>();
                int lim = Math.Min(count, Math.Max(0, (d.Length - baseOff) / 8));
                for (int k = 0; k < lim; k++)
                {
                    uint x = U32(d, baseOff + 8 * k);
                    float w = F32(d, baseOff + 8 * k + 4);
                    foreach (var (vw, vr) in ParseVariants(x, depth + 1)) found.Add((w * vw, vr));
                }
                return found;
            }
            if (d[0] == TypeRules)
            {
                var found = new List<(double, byte[])>();
                int o = 8;
                while (o + 8 <= d.Length)
                {
                    uint x = U32(d, o);
                    int n = (int)U32(d, o + 4);
                    if (n > 16 || o + 8 + 4 * n > d.Length) break;
                    double weight = 1.0;
                    for (int k = 0; k < n; k++)
                    {
                        uint cref = U32(d, o + 8 + 4 * k);
                        var c = game.FollowBytes(cref);
                        if (c is { Length: >= 12 } && c[0] == FactorVariable)
                            weight *= F32(c, 8);
                        else
                        {
                            var f = ParseFactor(cref);
                            if (f.Kind == "const") weight *= f.ConstantValue;
                        }
                    }
                    if (weight > 0)
                    {
                        foreach (var (vw, vr) in ParseVariants(x, depth + 1)) found.Add((weight * vw, vr));
                    }
                    o += 8 + 4 * n;
                }
                return found;
            }
            return [];
        }

        List<TransitionRule> ParseMixes(uint refIdx)
        {
            var acc = new Dictionary<(int, int, int, int, int, int), double>();
            foreach (var (weight, d) in ParseVariants(refIdx))
            {
                int move = Math.Clamp(I32(d, 12), -60000, 0);
                int fadeOut = Math.Clamp(I32(d, 20), 0, 60000);
                int shapeOut = game.HashAt(U32(d, 24)) is { } so && EqualPowerHashes.Contains(so) ? 1 : 0;
                int start = Math.Clamp(I32(d, 28), -60000, 60000);
                int fadeIn = Math.Clamp(I32(d, 32), 0, 60000);
                int shapeIn = game.HashAt(U32(d, 36)) is { } si && EqualPowerHashes.Contains(si) ? 1 : 0;
                var key = (move, fadeOut, shapeOut, start, fadeIn, shapeIn);
                acc[key] = acc.GetValueOrDefault(key) + weight;
            }
            return acc.Where(kv => kv.Value >= 0.0005)
                .Select(kv => new TransitionRule((int)Math.Round(kv.Value * 1000.0), kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Key.Item4, kv.Key.Item5, kv.Key.Item6))
                .ToList();
        }

        var result = new Dictionary<uint, StationProgrammeRules>();
        foreach (uint h in game.Index.Keys)
        {
            var d = game.GetBytes(h);
            if (d is null || d.Length < 68 || d[0] != TypeStation) continue;
            var root = game.FollowBytes(U32(d, 24));
            if (root is null || root.Length < 16 || root[0] != TypeRoot) continue;

            var sr = new StationProgrammeRules { IsTalkRadio = TalkStations.ContainsKey(h) };
            sr.Table[string.Empty] = ParseRows(U32(root, 8));
            int rc = Math.Min((int)U32(root, 12), (root.Length - 16) / 8);
            for (int k = 0; k < rc; k++)
                sr.Table[CatName(U32(root, 16 + 8 * k))] = ParseRows(U32(root, 20 + 8 * k));

            int p = 64 + 12 * (int)U32(d, 60);
            if (p + 4 <= d.Length)
            {
                int mc = Math.Min((int)U32(d, p), (d.Length - p - 4) / 8);
                for (int k = 0; k < mc; k++)
                {
                    uint nameRef = U32(d, p + 4 + 8 * k);
                    uint targetRef = U32(d, p + 8 + 8 * k);
                    if (nameRef == NoneRef || targetRef == NoneRef) continue;
                    var target = game.FollowBytes(targetRef);
                    if (target is null || target.Length == 0) continue;
                    var by = new Dictionary<string, List<TransitionRule>>(StringComparer.OrdinalIgnoreCase);
                    if (target[0] == TypeMixByNext && target.Length >= 12)
                    {
                        int tc = Math.Min((int)U32(target, 8), (target.Length - 12) / 8);
                        for (int i = 0; i < tc; i++)
                        {
                            var found = ParseMixes(U32(target, 16 + 8 * i));
                            if (found.Count > 0) by[CatName(U32(target, 12 + 8 * i))] = found;
                        }
                    }
                    else
                    {
                        var found = ParseMixes(targetRef);
                        if (found.Count > 0) by[string.Empty] = found;
                    }
                    if (by.Count > 0) sr.Transitions[CatName(nameRef)] = by;
                }
                p += 4 + 8 * (int)U32(d, p);
            }

            if (p + 4 <= d.Length)
            {
                int hc = Math.Min((int)U32(d, p), (d.Length - p - 4) / 12);
                for (int k = 0; k < hc; k++)
                {
                    uint rRef = U32(d, p + 4 + 12 * k);
                    int n = (int)U32(d, p + 8 + 12 * k);
                    uint mode = U32(d, p + 12 + 12 * k);
                    if (mode == 2) sr.History[CatName(rRef)] = n;
                    else if (mode == 1) sr.Sequence.Add(CatName(rRef));
                }
            }

            result[h] = sr;
        }
        return result;
    }

    private static Dictionary<uint, byte[]> ReadIndexObjectsOnly(byte[] data)
    {
        int length = (int)U32(data, 4);
        int p = 8 + length;
        for (int i = 0; i < 2; i++) p += 4 + (int)U32(data, p);
        int count = (int)U32(data, p);
        p += 4;
        var entries = new (uint Hash, int Off)[count];
        var offsets = new SortedSet<int> { length };
        for (int k = 0; k < count; k++)
        {
            uint h = U32(data, p + 8 * k);
            int o = (int)U32(data, p + 8 * k + 4);
            entries[k] = (h, o);
            offsets.Add(o);
        }
        var sorted = offsets.ToList();
        var endByOff = new Dictionary<int, int>(sorted.Count);
        for (int i = 0; i + 1 < sorted.Count; i++) endByOff[sorted[i]] = sorted[i + 1];

        var objs = new Dictionary<uint, byte[]>(count);
        foreach (var (h, o) in entries)
        {
            int end = endByOff.GetValueOrDefault(o, o);
            if (8 + o <= data.Length && 8 + end <= data.Length && end >= o)
                objs[h] = data.AsSpan(8 + o, end - o).ToArray();
        }
        return objs;
    }

    public static bool HasProgramme(StationProgrammeRules? rules) =>
        rules is not null && rules.Table.Values.SelectMany(r => r).Any(row => !CoreSongCategories.Contains(row.FollowerCategory));

    public static Dictionary<uint, (string Show, int Episode, int Part)> BuildShowParts()
    {
        var map = new Dictionary<uint, (string, int, int)>();
        foreach (var (_, prefix, shows) in TalkStations.Values)
        {
            foreach (var (key, title) in shows)
            {
                for (int e = 1; e <= 12; e++)
                    for (int p = 1; p <= 15; p++)
                        map[Joaat.Hash($"{prefix}_{key}_ep{e}_pt{p}") & RageConstants.StreamIdMask] = (title, e, p);
            }
        }
        return map;
    }

    /// <summary>
    /// Builds complete stations, podcasts, jukeboxes, and news directly from scanned AWC items + audio.rpf config.
    /// </summary>
    public static RadioIndexDocument BuildFullRadioIndex(
        string rpfPath,
        IReadOnlyList<AwcItem> items,
        IReadOnlyList<CreditsSong> creditSongs,
        IReadOnlyDictionary<uint, (string Title, string Artist, string Station)> creditFound,
        IReadOnlyDictionary<uint, string> cfgRawNames,
        AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        var configFiles = MetaFile.ReadConfigFiles(rpfPath);
        var game = ParseStations(configFiles);
        var rulesMap = ParseRules(configFiles);
        var advertWaves = game.Values.SelectMany(l => l).SelectMany(l => l).Where(t => t.Kind == "advert").Select(t => t.Wave).ToHashSet();
        var spelling = CreditsMatcher.ArtistNames(creditSongs);
        var showParts = BuildShowParts();
        var advertNames = NextJson.LoadOrDefault(paths.AdvertNamesFile, () => new AdvertNamesDto()).Adverts;

        // Proximity bank resolver matching awc_gamedata._Banks
        var byId = new Dictionary<uint, List<(AwcItem Item, AwcStreamInfo Stream)>>();
        // Full lookup including cue-bearing items (e.g. continuous club DJ sets with chapter cues).
        var byIdWithCues = new Dictionary<uint, List<(AwcItem Item, AwcStreamInfo Stream)>>();
        foreach (var it in items)
        {
            foreach (var s in it.Streams)
            {
                uint m = s.Id & RageConstants.StreamIdMask;
                if (!byIdWithCues.TryGetValue(m, out var allList)) byIdWithCues[m] = allList = [];
                allList.Add((it, s));
                if (it.Cues is { Count: > 0 }) continue;
                if (!byId.TryGetValue(m, out var list)) byId[m] = list = [];
                list.Add((it, s));
            }
        }

        var waveUsers = new Dictionary<(uint, uint), HashSet<uint>>();
        foreach (var (sh, lists) in game)
            foreach (var lst in lists)
                foreach (var tr in lst)
                {
                    if (!waveUsers.TryGetValue(tr.Wave, out var set)) waveUsers[tr.Wave] = set = [];
                    set.Add(sh);
                }
        var ownWaves = waveUsers.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key).ToHashSet();
        var homeBases = new Dictionary<uint, List<long>>();
        foreach (var (sh, lists) in game)
        {
            var bases = new SortedSet<long>();
            foreach (var lst in lists)
                foreach (var tr in lst)
                {
                    if (ownWaves.Contains(tr.Wave) && byId.TryGetValue(tr.Wave.StreamHash & RageConstants.StreamIdMask, out var cand) && cand.Count == 1)
                        bases.Add(cand[0].Item.BaseOffset);
                }
            homeBases[sh] = bases.ToList();
        }

        (AwcItem Item, AwcStreamInfo Stream)? FindBank(uint stationHash, (uint Bank, uint Stream) wave)
        {
            if (!byId.TryGetValue(wave.Stream & RageConstants.StreamIdMask, out var cand) || cand.Count == 0) return null;
            if (cand.Count == 1 || !homeBases.TryGetValue(stationHash, out var home) || home.Count == 0) return cand[0];
            return cand.MinBy(c =>
            {
                int idx = home.BinarySearch(c.Item.BaseOffset);
                if (idx >= 0) return 0L;
                idx = ~idx;
                long d1 = idx < home.Count ? Math.Abs(c.Item.BaseOffset - home[idx]) : long.MaxValue;
                long d2 = idx > 0 ? Math.Abs(c.Item.BaseOffset - home[idx - 1]) : long.MaxValue;
                return Math.Min(d1, d2);
            });
        }

        (string Title, string Artist) ResolveSongName(GameDataTrack tr, string station, uint sid)
        {
            if (!string.IsNullOrEmpty(tr.Title))
            {
                var hit = CreditsMatcher.Lookup(creditSongs, station, tr.Title, tr.Artists);
                if (hit.HasValue) return hit.Value;
            }
            if (creditFound.TryGetValue(sid, out var old) && old.Station.Equals(station, StringComparison.OrdinalIgnoreCase))
                return (old.Title, old.Artist);
            string name = !string.IsNullOrEmpty(tr.Title) ? tr.Title : cfgRawNames.GetValueOrDefault(sid, string.Empty);
            if (string.IsNullOrEmpty(name) && creditFound.TryGetValue(sid, out var oldAny))
                return (oldAny.Title, oldAny.Artist);
            if (string.IsNullOrEmpty(name)) return ("Unknown track", string.Empty);
            var hit2 = CreditsMatcher.Lookup(creditSongs, station, name, tr.Artists);
            if (hit2.HasValue) return hit2.Value;
            var who = tr.Artists.Where(a => a != "SPECIAL")
                .Select(a => spelling.TryGetValue(a.Replace("_", "").ToLowerInvariant(), out string? sp) ? sp : GameConfigReader.PrettySlug(a));
            return (GameConfigReader.PrettySlug(name), string.Join(", ", who));
        }

        static RadioTrackEntry MakeTrack(AwcItem it, AwcStreamInfo s, string station, string title, string artist, RadioCategory cat, string poolCat) => new()
        {
            BaseOffset = it.BaseOffset,
            Length = it.Length ?? 0,
            StreamIndex = s.Index,
            StreamId = s.Id,
            DurationSeconds = s.Seconds,
            Headroom = s.Headroom,
            Channels = s.Channels,
            Title = title,
            Artist = artist,
            Station = station,
            Category = cat,
            PoolCategory = poolCat,
        };

        var doc = new RadioIndexDocument { SchemaVersion = NextJson.CurrentSchemaVersion };

        foreach (var (sh, lists) in game)
        {
            bool isTalk = TalkStations.TryGetValue(sh, out var talkInfo);
            string stationName = isTalk ? talkInfo.Name : MusicStations[sh];
            rulesMap.TryGetValue(sh, out var ownRules);

            var st = new RadioStationDefinition
            {
                Name = stationName,
                LogoPath = StationLogoCatalog.ResolveIconPath(stationName, paths),
            };

            if (HasProgramme(ownRules))
            {
                var usedCats = ownRules!.Table.Values.SelectMany(r => r).Select(r => r.FollowerCategory).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var kept = new Dictionary<string, string>(StringComparer.Ordinal);
                var bedsSeen = new HashSet<string>(StringComparer.Ordinal);

                foreach (var lst in lists)
                {
                    foreach (var tr in lst)
                    {
                        string cat = tr.Kind;
                        if (cat == "music_bed")
                        {
                            var hit = FindBank(sh, tr.Wave);
                            if (hit is { } h && bedsSeen.Add($"{h.Item.BaseOffset}_{h.Stream.Index}"))
                                st.MusicBeds.Add(MakeTrack(h.Item, h.Stream, stationName, string.Empty, string.Empty, RadioCategory.MusicBeds, "music_bed"));
                            continue;
                        }
                        if (!usedCats.Contains(cat) || cat == "news") continue;
                        var bankHit = FindBank(sh, tr.Wave);
                        if (bankHit is not { } bh) continue;

                        bool isSongCat = CoreSongCategories.Contains(cat);
                        double minSec = isSongCat ? SongMinSeconds : cat == "advert" ? AdMinSeconds : JingleMinSeconds;
                        if (bh.Stream.Seconds < minSec) continue;

                        string key = $"{bh.Item.BaseOffset}_{bh.Stream.Index}";
                        if (!kept.ContainsKey(key))
                        {
                            bool isAd = cat == "advert" || (!isSongCat && advertWaves.Contains(tr.Wave));
                            if (isSongCat)
                            {
                                var (title, artist) = ResolveSongName(tr, stationName, bh.Stream.Id & RageConstants.StreamIdMask);
                                var dup = st.Songs.FirstOrDefault(x => x.Title == title && x.Artist == artist && Math.Abs(x.DurationSeconds - bh.Stream.Seconds) < 1.0);
                                if (dup is not null && cat == "music")
                                {
                                    kept[key] = dup.Key;
                                }
                                else
                                {
                                    st.Songs.Add(MakeTrack(bh.Item, bh.Stream, stationName, title, artist, RadioCategory.Songs, cat));
                                    kept[key] = key;
                                }
                            }
                            else
                            {
                                string title = isAd && advertNames.TryGetValue($"{bh.Stream.Id:X8}", out string? an) ? an : string.Empty;
                                string artist = string.Empty;
                                if (!isAd && isTalk && showParts.TryGetValue(bh.Stream.Id & RageConstants.StreamIdMask, out var sp))
                                {
                                    title = sp.Show;
                                    artist = $"Episode {sp.Episode}";
                                }
                                bool isShort = bh.Stream.Seconds <= JingleMaxSeconds && !CoreTalkCategories.Contains(cat);
                                var entry = MakeTrack(bh.Item, bh.Stream, stationName, title, artist,
                                    isAd ? RadioCategory.Adverts : isShort ? RadioCategory.Jingles : RadioCategory.DjTalk, cat);
                                if (isAd) st.Adverts.Add(entry);
                                else if (isShort) st.Jingles.Add(entry);
                                else st.Talk.Add(entry);

                                if (isAd && cat != "advert") ownRules.AdvertKeys.Add(key);
                                kept[key] = key;
                            }
                        }

                        if (!ownRules.Pools.TryGetValue(cat, out var pool)) ownRules.Pools[cat] = pool = [];
                        if (!pool.Contains(kept[key])) pool.Add(kept[key]);
                    }
                }

                if (isTalk)
                {
                    foreach (var t in st.Talk) { t.IsShow = true; st.Songs.Add(t); }
                    st.Talk.Clear();
                    st.MusicBeds.Clear();
                }

                st.Rules = ownRules;
                st.HasNews = usedCats.Contains("news");
            }
            else if (!isTalk)
            {
                var used = new HashSet<(long, int)>();
                foreach (var lst in lists)
                    foreach (var tr in lst)
                    {
                        var hit = FindBank(sh, tr.Wave);
                        if (hit is not { } bh || (!tr.IsMusic && string.IsNullOrEmpty(tr.Title)) || bh.Stream.Seconds < SongMinSeconds) continue;
                        if (!used.Add((bh.Item.BaseOffset, bh.Stream.Index))) continue;
                        var (title, artist) = ResolveSongName(tr, stationName, bh.Stream.Id & RageConstants.StreamIdMask);
                        if (!st.Songs.Any(x => x.Title == title && x.Artist == artist && Math.Abs(x.DurationSeconds - bh.Stream.Seconds) < 1.0))
                            st.Songs.Add(MakeTrack(bh.Item, bh.Stream, stationName, title, artist, RadioCategory.Songs, "music"));
                    }
                foreach (var lst in lists)
                    foreach (var tr in lst)
                    {
                        var hit = FindBank(sh, tr.Wave);
                        if (hit is { } bh && ownWaves.Contains(tr.Wave) && !advertWaves.Contains(tr.Wave) && string.IsNullOrEmpty(tr.Title)
                            && bh.Stream.Seconds >= JingleMinSeconds && bh.Stream.Seconds <= JingleMaxSeconds
                            && used.Add((bh.Item.BaseOffset, bh.Stream.Index)))
                        {
                            st.Jingles.Add(MakeTrack(bh.Item, bh.Stream, stationName, string.Empty, string.Empty, RadioCategory.Jingles, "ident"));
                        }
                    }
            }

            if (st.Songs.Count > 0) doc.Stations.Add(st);
        }

        // Podcasts
        foreach (var (podName, waves) in ParsePodcasts(configFiles))
        {
            var eps = new List<RadioTrackEntry>();
            int n = 0;
            foreach (var w in waves)
            {
                if (!byId.TryGetValue(w.Stream & RageConstants.StreamIdMask, out var cand) || cand.Count == 0) { eps.Clear(); break; }
                n++;
                var (it, s) = cand[0];
                eps.Add(MakeTrack(it, s, podName, $"Episode {n}", podName, RadioCategory.TalkAndNews, "podcast"));
            }
            if (eps.Count > 0)
            {
                doc.Podcasts.Add(new PodcastDefinition
                {
                    Name = podName,
                    CoverPath = StationLogoCatalog.ResolveIconPath(podName, paths),
                    Episodes = eps,
                });
            }
        }

        // News
        var newsAdded = new HashSet<(long, int)>();
        foreach (var w in ParseNews(configFiles))
        {
            if (byId.TryGetValue(w.Stream & RageConstants.StreamIdMask, out var cand) && cand.Count > 0)
            {
                var (it, s) = cand[0];
                if (s.Seconds >= AdMinSeconds && newsAdded.Add((it.BaseOffset, s.Index)))
                    doc.News.Add(MakeTrack(it, s, "News", "News Bulletin", string.Empty, RadioCategory.TalkAndNews, "news"));
            }
        }

        // Jukeboxes
        foreach (var (jbName, waves) in ParseJukeboxes(configFiles))
        {
            var tracks = new List<RadioTrackEntry>();
            int unnamed = 0;
            foreach (var w in waves.Distinct())
            {
                if (!byId.TryGetValue(w.Stream & RageConstants.StreamIdMask, out var cand) || cand.Count == 0) continue;
                var (it, s) = cand[0];
                if (s.Seconds < SongMinSeconds) continue;
                string title, artist;
                if (creditFound.TryGetValue(s.Id, out var cf)) (title, artist) = (cf.Title, cf.Artist);
                else { unnamed++; title = $"Unnamed song {unnamed}"; artist = "Unknown artist"; }
                tracks.Add(MakeTrack(it, s, jbName, title, artist, RadioCategory.Songs, "music"));
            }
            if (tracks.Count > 0) doc.Jukeboxes[jbName] = tracks;
        }

        // Venues and clubs (Python awc_radio.add_venues): places that play their own music become stations too.
        try
        {
            foreach (var (name, tracks) in ParseVenues(configFiles))
            {
                var st = new RadioStationDefinition { Name = name, LogoPath = StationLogoCatalog.ResolveIconPath(name, paths) };
                int unnamed = 0;
                foreach (var tr in tracks)
                {
                    if (!byId.TryGetValue(tr.Wave.StreamHash & RageConstants.StreamIdMask, out var cand) || cand.Count == 0) continue;
                    var (it, s) = cand[0];
                    if (s.Seconds < SongMinSeconds) continue;
                    string title, artist;
                    if (creditFound.TryGetValue(s.Id, out var cf)) (title, artist) = (cf.Title, cf.Artist);
                    else { unnamed++; title = $"Unnamed song {unnamed}"; artist = "Unknown artist"; }
                    st.Songs.Add(MakeTrack(it, s, name, title, artist, RadioCategory.Songs, "music"));
                }
                if (st.Songs.Count > 0) doc.Stations.Add(st);
            }

            foreach (var (name, (dj, tracks)) in ParseClubs(configFiles))
            {
                var set = new RadioTrackEntry { Title = "DJ set", Artist = dj, Station = name, Category = RadioCategory.DjSet, PoolCategory = "set", IsDjSet = true };
                var parts = new List<RadioTrackEntry>();
                var chapters = new List<MixChapter>();
                double partStartSec = 0.0;
                foreach (var layers in tracks)
                {
                    var ids = layers.Select(w => w.Stream & RageConstants.StreamIdMask).ToList();
                    uint main = ids.FirstOrDefault(ClubMainLayers.Contains, ids[0]);
                    if (!byIdWithCues.TryGetValue(main, out var cand) || cand.Count == 0) { parts.Clear(); chapters.Clear(); break; }
                    var (it, s) = cand[0];
                    var part = MakeTrack(it, s, name, string.Empty, string.Empty, RadioCategory.DjSet, "set");
                    if (it.Cues is { Count: > 0 })
                    {
                        foreach (var cue in it.Cues)
                        {
                            if (cue.Length < 2) continue;
                            double sec = cue[0].ValueKind == System.Text.Json.JsonValueKind.Number ? cue[0].GetDouble() : 0.0;
                            int trackId = cue[1].ValueKind == System.Text.Json.JsonValueKind.Number ? cue[1].GetInt32() : 0;
                            chapters.Add(new MixChapter(Math.Round(partStartSec + sec, 2), $"Track {trackId}", dj));
                        }
                    }
                    partStartSec += part.DurationSeconds;
                    if (parts.Count == 0)
                    {
                        set.BaseOffset = part.BaseOffset;
                        set.Length = part.Length;
                        set.StreamIndex = part.StreamIndex;
                        set.StreamId = part.StreamId;
                        set.Headroom = part.Headroom;
                        set.Channels = part.Channels;
                        set.DurationSeconds = part.DurationSeconds;
                    }
                    parts.Add(part);
                }
                if (parts.Count != tracks.Count || parts.Count == 0) continue;
                if (chapters.Count > 0) set.Chapters = chapters;
                if (parts.Count > 1)
                {
                    set.DurationSeconds = Math.Round(parts.Sum(p => p.DurationSeconds), 2);
                    set.Parts = parts.Select(p => new RadioPartRef(p.BaseOffset, p.StreamIndex, p.Length)).ToList();
                }
                doc.Stations.Add(new RadioStationDefinition
                {
                    Name = name,
                    LogoPath = StationLogoCatalog.ResolveIconPath(name, paths),
                    IsClubOrMix = true,
                    Songs = [set],
                });
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Python: except (OSError, ValueError) — a config that cannot be read leaves the venues out.
        }

        doc.Stations.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return doc;
    }
}
