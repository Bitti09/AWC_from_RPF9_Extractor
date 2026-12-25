using System.Text.Json;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Hashing;
using Awc.Plugin.Rage.Metadata;
using Awc.Plugin.Rage.Mission;
using Awc.Plugin.Rage.Score;
using Awc.Radio.Engine.Music;
using Awc.Radio.Engine.Packs;
using Awc.Radio.Engine.Podcasts;
using Awc.Radio.Engine.Radio;
using Xunit;

namespace Awc.Tests;

public sealed class ParityVerificationTests
{
    [Fact]
    public void BuildPlainDaySchedule_MatchesPythonHashOrderAndIndexing()
    {
        var station = new RadioStationDefinition
        {
            Name = "Flash FM",
            Songs =
            [
                new RadioTrackEntry { BaseOffset = 300, StreamIndex = 0, DurationSeconds = 180, Title = "Song C", Artist = "Artist C" },
                new RadioTrackEntry { BaseOffset = 100, StreamIndex = 0, DurationSeconds = 180, Title = "Song A", Artist = "Artist A" },
                new RadioTrackEntry { BaseOffset = 200, StreamIndex = 0, DurationSeconds = 180, Title = "Song B", Artist = "Artist B" },
            ],
            Jingles =
            [
                new RadioTrackEntry { BaseOffset = 900, StreamIndex = 0, DurationSeconds = 8, Title = "Jingle 1" },
            ],
        };

        var sched = new RadioStationSchedule(station, contentFlags: RadioContentFlags.Jingles);
        var items = sched.GetItemsFrom(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), 5);
        Assert.Equal(5, items.Count);

        // Verify pass 1 order equals ascending Crc32Hash("Flash FM", day, 1, key)
        long day = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() / 86400L;
        var expectedFirstThree = station.Songs
            .OrderBy(s => s.Key, StringComparer.Ordinal)
            .OrderBy(s => RadioStationSchedule.Crc32Hash("Flash FM", day, 1, s.Key))
            .Select(s => s.Key)
            .ToList();

        var actualSongs = items.Where(i => i.Kind == "song").Take(3).Select(i => i.Track.Key).ToList();
        Assert.Equal(expectedFirstThree, actualSongs);
    }

    [Fact]
    public void OnDemandCatalog_MultiTokenSearch_And_SeparateJukeboxes_And_ShuffledDeck()
    {
        var t1 = new RadioTrackEntry { BaseOffset = 1, StreamIndex = 0, DurationSeconds = 200, Title = "Out of Touch", Artist = "Hall & Oates", Station = "Flash FM" };
        var t2 = new RadioTrackEntry { BaseOffset = 2, StreamIndex = 0, DurationSeconds = 210, Title = "Self Control", Artist = "Laura Branigan", Station = "Flash FM" };
        var t3 = new RadioTrackEntry { BaseOffset = 3, StreamIndex = 0, DurationSeconds = 190, Title = "Unknown track", Artist = "Nobody", Station = "Flash FM" };
        var st = new RadioStationDefinition { Name = "Flash FM", Songs = [t1, t2, t3] };

        var jukeboxes = new Dictionary<string, List<RadioTrackEntry>>
        {
            ["Rusty Anchor Jukebox"] = [t1],
            ["Vice Diner Jukebox"] = [t2],
        };

        var catalog = OnDemandCatalog.Build([st], null, jukeboxes);
        Assert.Equal(2, catalog.AllSongs.Count); // t3 ("Unknown track") excluded
        Assert.Contains(catalog.Playlists, p => p.Name == "Rusty Anchor Jukebox");
        Assert.Contains(catalog.Playlists, p => p.Name == "Vice Diner Jukebox");

        // Multi-token search across artist + title
        var filtered = OnDemandCatalog.FilterAndSort(catalog.AllSongs, "oates touch");
        Assert.Single(filtered);
        Assert.Equal("Out of Touch", filtered[0].Title);

        // 3-state RepeatMode.One repeats same track on auto-advance
        var q = new MusicQueue { RepeatMode = RepeatMode.One };
        q.SetQueue([t1, t2], 0);
        Assert.Equal(t1.Key, q.Next(manual: false)?.Key);
        Assert.Equal(t2.Key, q.Next(manual: true)?.Key);
    }

    [Fact]
    public void PodcastPositionStore_TracksHeardAndResumeEpisode()
    {
        var ep1 = new RadioTrackEntry { BaseOffset = 10, StreamIndex = 0, DurationSeconds = 600, Title = "Ep 1" };
        var ep2 = new RadioTrackEntry { BaseOffset = 20, StreamIndex = 0, DurationSeconds = 600, Title = "Ep 2" };
        var show = new PodcastDefinition { Name = "Drunk Kings", Episodes = [ep1, ep2] };

        var store = new PodcastPositionStore();
        store.SetPosition(ep1, 120.0, show.Name);
        Assert.Equal(120.0, store.GetResumePosition(ep1));
        Assert.Equal("continue at 2:00", store.FormatEpisodeStatus(ep1));
        Assert.Equal(ep1.Key, store.PickResumeEpisode(show)?.Key);

        // Entering 15s end zone marks episode as heard and advances resume pick to Ep 2
        store.SetPosition(ep1, 590.0, show.Name);
        Assert.True(store.IsHeard(ep1));
        Assert.Equal("heard", store.FormatEpisodeStatus(ep1));
        Assert.Equal(ep2.Key, store.PickResumeEpisode(show)?.Key);
    }

    [Fact]
    public void AndroidPackExporter_WritesPackJavaCompatibleManifestSchema()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"awc_pack_test_{Guid.NewGuid():N}");
        try
        {
            var index = new RadioIndexDocument
            {
                Stations =
                [
                    new RadioStationDefinition
                    {
                        Name = "Wave 103",
                        Songs = [new RadioTrackEntry { BaseOffset = 0, StreamIndex = 0, DurationSeconds = 200, Title = "Relax", Artist = "FGTH" }],
                    }
                ],
                Podcasts =
                [
                    new PodcastDefinition
                    {
                        Name = "Final Act",
                        Episodes = [new RadioTrackEntry { BaseOffset = 0, StreamIndex = 0, DurationSeconds = 400, Title = "Episode 1" }],
                    }
                ],
                News = [new RadioTrackEntry { BaseOffset = 0, StreamIndex = 0, DurationSeconds = 45, Title = "Bulletin" }],
            };

            int written = AndroidPackExporter.ExportAll(string.Empty, index, null, tmpDir);
            Assert.Equal(3, written);

            using (var r = new AwcPackReader(Path.Combine(tmpDir, "wave_103.radiopak")))
            using (var doc = JsonDocument.Parse(r.ManifestJson))
            {
                var root = doc.RootElement;
                Assert.Equal(JsonValueKind.String, root.GetProperty("created").ValueKind);
                Assert.EndsWith("Z", root.GetProperty("created").GetString());
                Assert.Equal(JsonValueKind.Array, root.GetProperty("stations").ValueKind);
                var song = root.GetProperty("stations")[0].GetProperty("songs")[0];
                Assert.Equal("Relax", song.GetProperty("t").GetString());
                Assert.Equal("FGTH", song.GetProperty("a").GetString());
            }

            using (var r = new AwcPackReader(Path.Combine(tmpDir, "final_act.podpak")))
            using (var doc = JsonDocument.Parse(r.ManifestJson))
            {
                var root = doc.RootElement;
                Assert.Equal(JsonValueKind.Array, root.GetProperty("stations").ValueKind);
                Assert.Equal(0, root.GetProperty("stations").GetArrayLength());
                Assert.Equal(JsonValueKind.Array, root.GetProperty("podcasts").ValueKind);
                Assert.True(root.GetProperty("podcasts")[0].TryGetProperty("episodes", out _));
            }

            using (var r = new AwcPackReader(Path.Combine(tmpDir, "news.newspak")))
            using (var doc = JsonDocument.Parse(r.ManifestJson))
            {
                var root = doc.RootElement;
                Assert.Equal(JsonValueKind.Array, root.GetProperty("news").ValueKind);
                Assert.Equal("News", root.GetProperty("news")[0].GetProperty("name").GetString());
                Assert.Equal(1, root.GetProperty("news")[0].GetProperty("items").GetArrayLength());
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AndroidPackExporter_VenueClubGoOutAsPlaylistPacksNotStationPacks()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"awc_pack_venue_{Guid.NewGuid():N}");
        try
        {
            var index = new RadioIndexDocument
            {
                Stations =
                [
                    new RadioStationDefinition
                    {
                        Name = "Thrillbilly Mud Club",
                        IsClubOrMix = true,
                        Songs = [new RadioTrackEntry { BaseOffset = 0, StreamIndex = 0, DurationSeconds = 200, Title = "Banjo", Artist = "Someone" }],
                    },
                ],
            };

            int written = AndroidPackExporter.ExportAll(string.Empty, index, null, tmpDir);
            Assert.Equal(1, written);

            string pack = Path.Combine(tmpDir, "thrillbilly_mud_club.playlistpak");
            Assert.True(File.Exists(pack));

            using var r = new AwcPackReader(pack);
            using var doc = JsonDocument.Parse(r.ManifestJson);
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("stations").GetArrayLength());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("playlists").ValueKind);
            Assert.Equal("Banjo", root.GetProperty("playlists")[0].GetProperty("songs")[0].GetProperty("t").GetString());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void MissionMixEngine_LoadNameFile_ParsesMultiColumnTsvAliasesAndPrefixes()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"awc_names_{Guid.NewGuid():N}.tsv");
        try
        {
            uint h1 = Joaat.Hash("MI_CHASE_START");
            uint h2 = Joaat.Hash("MI_ESCAPE_END");
            File.WriteAllLines(tmp,
            [
                "hash32\thash29\ttext",
                $"0x{h1:X8}\t0x12345678\tMI_CHASE_START | mi_chase_alt ?",
                $"0x{h2:X8}\t0x87654321\t$MI_ESCAPE_END ??",
            ]);

            var map = MissionMixEngine.LoadNameFile(tmp);
            Assert.Equal("MI_CHASE_START", map[h1]);
            Assert.Equal("MI_ESCAPE_END", map[h2]);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void ScoreEngine_NormalizesGroupNames_And_NameStore_RoundTripsQuotedCsv()
    {
        Assert.Equal("openworld", ScoreEngine.NormalizeGroup("open_world"));
        Assert.Equal("mission", ScoreEngine.NormalizeGroup("missions"));
        Assert.Equal("compound", ScoreEngine.NormalizeGroup("compounds"));
        Assert.Equal("activity", ScoreEngine.NormalizeGroup("activities"));

        string tmpStore = Path.Combine(Path.GetTempPath(), $"awc_store_{Guid.NewGuid():N}.json");
        string tmpCsv = Path.Combine(Path.GetTempPath(), $"awc_tpl_{Guid.NewGuid():N}.csv");
        try
        {
            var store = new NameStore(tmpStore);
            store.Set(0x12345678, "Song; With Semicolon", "Artist, Inc.", "Flash FM");
            store.WriteTemplate(tmpCsv, [(0x12345678u, "audio.rpf", "Flash FM")]);

            var store2 = new NameStore(tmpStore + ".2.json");
            var (matched, _) = store2.ImportFile(tmpCsv, [0x12345678u]);
            Assert.Equal(1, matched);
            var rec = store2.Get(0x12345678u);
            Assert.NotNull(rec);
            Assert.Equal("Song; With Semicolon", rec!.Title);
            Assert.Equal("Artist, Inc.", rec.Artist);
            Assert.Equal("Flash FM", rec.Station);
        }
        finally
        {
            if (File.Exists(tmpStore)) File.Delete(tmpStore);
            if (File.Exists(tmpStore + ".2.json")) File.Delete(tmpStore + ".2.json");
            if (File.Exists(tmpCsv)) File.Delete(tmpCsv);
        }
    }

    [Fact]
    public void ScoreCatalogBuilder_Classify_MatchesPythonRules()
    {
        Assert.Equal(("openworld", "Events", "Killingspree"), ScoreCatalogBuilder.Classify("KILLINGSPREE", openWorld: true));
        Assert.Equal(("openworld", "AA", "Chase"), ScoreCatalogBuilder.Classify("OWM_AA_CHASE_A", openWorld: true));
        Assert.Equal(("activity", "Drone Race", "Final LAP"), ScoreCatalogBuilder.Classify("DRN_RACE_FINAL_LAP", openWorld: false));
        Assert.Equal(("compound", "Docks Compound", "Stealth"), ScoreCatalogBuilder.Classify("DOCKS_COMPOUND_STEALTH", openWorld: false));
        Assert.Equal(("mission", "ROB Bank", "Escape"), ScoreCatalogBuilder.Classify("ROB_BANK_ESCAPE", openWorld: false));
    }

    [Fact]
    public void SoundtrackAlbum_And_DjQuietFloor_MatchPythonFormulas()
    {
        Assert.Equal(57, SoundtrackAlbum.Tracks.Length);
        Assert.Equal(19, GameDataCatalog.MusicStations.Count);
        Assert.Equal(2, GameDataCatalog.TalkStations.Count);
        Assert.Equal(5, GameDataCatalog.Podcasts.Length);

        var st = new RadioStationDefinition
        {
            Name = "Flash FM",
            Songs = [new RadioTrackEntry { BaseOffset = 100, StreamIndex = 0, StreamId = 0x010CD333, DurationSeconds = 180, Title = "Unknown track", Artist = "" }],
        };
        SoundtrackAlbum.NameKnown([st]);
        Assert.Equal("Ras Menilik Congo (Harp)", st.Songs[0].Title);
        Assert.Equal("Augustus Pablo", st.Songs[0].Artist);

        // Silent mono PCM at 8000 Hz should have quiet floor <= -40 dB (BedQuietFloorDb)
        var silent = new short[8000 * 2];
        double floor = Awc.Radio.Engine.Dj.DjMetadataReader.ComputeQuietFloorDb(silent, 8000);
        Assert.True(floor <= Awc.Radio.Engine.Dj.DjMetadataReader.BedQuietFloorDb);
    }

    [Fact]
    public void RadioTrackEntry_KeySuffixes_And_RpfEntryDetectedType_MatchPython()
    {
        var multiPart = new RadioTrackEntry
        {
            BaseOffset = 1000,
            StreamIndex = 0,
            Parts = [new RadioPartRef(1000, 0, 0), new RadioPartRef(2000, 0, 0), new RadioPartRef(3000, 0, 0)],
        };
        Assert.Equal("1000_0x3", multiPart.Key);

        var multiStem = new RadioTrackEntry
        {
            BaseOffset = 5000,
            StreamIndex = 0,
            Stems = [0, 1, 2, 3],
        };
        Assert.Equal("5000_0s4", multiStem.Key);

        var mixCut = new RadioTrackEntry
        {
            BaseOffset = 7000,
            StreamIndex = 1,
            Cut = [123.4, 300.0],
        };
        Assert.Equal("7000_1c123", mixCut.Key);

        var xmlEntry = new Awc.Plugin.Rage.Rpf.RpfEntry { Kind = "zlib", Head = "<root></root>"u8.ToArray() };
        Assert.Equal("xml", xmlEntry.DetectedType);
    }
}
