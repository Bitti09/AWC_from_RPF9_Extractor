using System.IO.Compression;
using System.Text;
using Awc.Core;
using Awc.Plugin.Rage.Config;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Hashing;
using Awc.Core.Localization;
using Awc.Plugin.Rage.Mission;
using Awc.Plugin.Rage.Score;
using Awc.Core.Storage;
using Awc.Radio.Engine.Music;
using Awc.Radio.Engine.Packs;
using Awc.Radio.Engine.Podcasts;
using Awc.Radio.Engine.Radio;
using Xunit;
using Awc.Plugin.Rage;

namespace Awc.Tests;

public sealed class CoreAndRadioEngineTests
{
    [Fact]
    public void LegacyDataMigrator_MigratesNonDestructivelyToNextSchema()
    {
        string root = Path.Combine(Path.GetTempPath(), $"awc_mig_{Guid.NewGuid():N}");
        string legacy = Path.Combine(root, "AWC-Tool");
        string next = Path.Combine(root, "AWC-Tool-next");
        try
        {
            Directory.CreateDirectory(Path.Combine(legacy, "icons"));
            Directory.CreateDirectory(Path.Combine(legacy, "cache"));
            File.WriteAllText(Path.Combine(legacy, "settings.json"), """{"lang":"de","theme":"Light","cache":true}""");
            File.WriteAllText(Path.Combine(legacy, "radio.json"), """{"rpf":"D:/game/audio.rpf","fade":5.5,"dj":true,"content":["dj","news","jingle"],"podcasts":{"100_0":42.5}}""");
            File.WriteAllText(Path.Combine(legacy, "advert_names.json"), """{"1A2B3C4D":"Sprunk"}""");
            File.WriteAllText(Path.Combine(legacy, "group_names.json"), """{"d:\\game\\audio.rpf":{"~auto":[5,6],"5":"Afrobank FM"}}""");
            File.WriteAllText(Path.Combine(legacy, "score.json"), """{"v":10,"path":"D:/game/audio.rpf","pieces":[{"id":"p1","name":"OWM_A","group":"openworld","sub":"AA","title":"Loop","bpm":null,"sec":45.2,"parts":[{"sec":45.2,"clips":[[100,200,300,2,1,"DRUMS",0.0,0,0,250,305419896,2]]}]}]}""");
            File.WriteAllBytes(Path.Combine(legacy, "icons", "flash.png"), [0x89, 0x50, 0x4E, 0x47]);

            var paths = new AppPaths(next, legacy);
            var rec = LegacyDataMigrator.RunIfNeeded(paths);
            Assert.NotNull(rec);
            Assert.True(File.Exists(paths.MigrationMarkerFile));
            Assert.True(File.Exists(paths.ToolSettingsFile));
            Assert.True(File.Exists(paths.RadioSettingsFile));
            Assert.True(File.Exists(paths.GroupNamesFile));
            Assert.True(File.Exists(Path.Combine(paths.IconsDir, "flash.png")));

            var grpCfg = NextJson.LoadOrDefault(paths.GroupNamesFile, () => new GroupNamesDto());
            Assert.Equal("Afrobank FM", grpCfg.Groups["d:\\game\\audio.rpf"]["5"]);

            var scoreDoc = ScoreEngine.LoadCache(paths);
            Assert.Single(scoreDoc.Pieces);
            Assert.Equal("Loop", scoreDoc.Pieces[0].Title);
            Assert.Equal(0.0, scoreDoc.Pieces[0].Bpm);
            Assert.Single(scoreDoc.Pieces[0].Stems);
            Assert.Equal("DRUMS", scoreDoc.Pieces[0].Stems[0].StemName);

            var toolCfg = NextJson.LoadOrDefault(paths.ToolSettingsFile, () => new ToolSettingsDto());
            Assert.Equal("de", toolCfg.Language);
            Assert.Equal("Light", toolCfg.Theme);

            var radioCfg = NextJson.LoadOrDefault(paths.RadioSettingsFile, () => new RadioSettingsDto());
            Assert.Equal("D:/game/audio.rpf", radioCfg.RpfPath);
            Assert.Equal(5.5, radioCfg.CrossfadeSeconds);
            Assert.True(radioCfg.DjOverSongs);
            Assert.True(radioCfg.ContentNews);
            Assert.True(radioCfg.ContentDjTalk);
            Assert.False(radioCfg.ContentAdverts);
            Assert.Equal(42.5, radioCfg.PodcastPositions["100_0"]);

            // Second run is a no-op because migration.json exists
            Assert.Null(LegacyDataMigrator.RunIfNeeded(paths));
            // Legacy folder remains untouched
            Assert.True(File.Exists(Path.Combine(legacy, "settings.json")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void I18n_SwitchesBetweenEnglishAndGerman()
    {
        I18n.CurrentLanguage = "en";
        Assert.Equal("Play", I18n.Tr("btn_play"));
        I18n.CurrentLanguage = "de";
        Assert.Equal("Abspielen", I18n.Tr("btn_play"));
        I18n.CurrentLanguage = "en";
    }

    [Fact]
    public void GameConfigReader_InflatesZlibAndResolvesStreamIds()
    {
        byte[] payload = Encoding.Latin1.GetBytes("RADIO_FLASH_FM\0MY_COOL_TRACK_01\0OTHER_STR");
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x01, 0x02]); // leading noise
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zs.Write(payload);
        }

        var blobs = GameConfigReader.InflateZlibBlocks(ms.ToArray());
        Assert.Single(blobs);
        var strings = GameConfigReader.ExtractConfigStrings(blobs);
        Assert.Contains("MY_COOL_TRACK_01", strings);

        uint wanted = Joaat.Hash("MY_COOL_TRACK_01") & 0x1FFFFFFFu;
        var resolved = GameConfigReader.ResolveStreamIds(strings, new HashSet<uint> { wanted });
        Assert.Equal("My Cool Track 01", resolved[wanted]);
    }

    [Fact]
    public void MissionMixEngine_SuggestsBranchesAndParsesScripts()
    {
        var pieces = new List<ScorePiece>
        {
            new() { Id = "1", Subgroup = "CG_RAID", Name = "CG_RAID_START", Title = "Start", DurationSeconds = 30, Bpm = 100 },
            new() { Id = "2", Subgroup = "CG_RAID", Name = "CG_RAID_STEALTH", Title = "Stealth", DurationSeconds = 60, Bpm = 100 },
            new() { Id = "3", Subgroup = "CG_RAID", Name = "CG_RAID_CAUGHT_SHOOTOUT", Title = "Caught", DurationSeconds = 50, Bpm = 130 },
            new() { Id = "4", Subgroup = "CG_RAID", Name = "CG_RAID_ENDING", Title = "Ending", DurationSeconds = 25, Bpm = 100 },
        };

        var branches = MissionMixEngine.SuggestBranches(pieces);
        Assert.True(branches.Count >= 2);
        Assert.Contains(branches, b => b.Label.Contains("Stealth", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(branches, b => b.Label.Contains("Caught", StringComparison.OrdinalIgnoreCase));

        uint hStart = Joaat.Hash("CG_RAID_START");
        string cScript = $"void func_1() {{ TRIGGER_MUSIC_EVENT(0x{hStart:X8}); }}";
        Assert.Equal("spark", MissionMixEngine.DetectFormat(cScript));
        var (calls, hashes) = MissionMixEngine.ParseScriptText(cScript, "spark");
        Assert.Equal(1, calls);
        Assert.Contains(hStart, hashes);
    }

    [Fact]
    public void RadioStationSchedule_IsDeterministicAndBuildsLiveEpg()
    {
        var station = new RadioStationDefinition
        {
            Name = "Flash FM",
            HasNews = true,
            Songs =
            [
                new RadioTrackEntry { BaseOffset = 100, StreamIndex = 0, Title = "Track A", Artist = "Artist 1", DurationSeconds = 180 },
                new RadioTrackEntry { BaseOffset = 200, StreamIndex = 0, Title = "Track B", Artist = "Artist 2", DurationSeconds = 200 },
            ],
            Jingles =
            [
                new RadioTrackEntry { BaseOffset = 300, StreamIndex = 0, Title = "Jingle 1", DurationSeconds = 6, Category = RadioCategory.Jingles },
            ],
        };

        var sched1 = new RadioStationSchedule(station);
        var sched2 = new RadioStationSchedule(station);
        var now = new DateTimeOffset(2026, 12, 9, 14, 30, 0, TimeSpan.Zero);

        var (it1, off1) = sched1.GetCurrentItem(now);
        var (it2, off2) = sched2.GetCurrentItem(now);
        Assert.NotNull(it1);
        Assert.Equal(it1!.Track.Key, it2!.Track.Key);
        Assert.Equal(off1, off2, precision: 6);

        var epg = sched1.GetUpcomingEpg(now, maxItems: 10);
        Assert.Equal(10, epg.Count);
        Assert.True(epg[0].IsCurrent);
    }

    [Fact]
    public void OnDemandCatalogAndPodcastStore_WorkAsExpected()
    {
        var st = new RadioStationDefinition
        {
            Name = "Emotion 98.3",
            Songs =
            [
                new RadioTrackEntry { BaseOffset = 1, StreamIndex = 0, Title = "Zebra", Artist = "Beta", Station = "Emotion 98.3", DurationSeconds = 210 },
                new RadioTrackEntry { BaseOffset = 2, StreamIndex = 0, Title = "Alpha", Artist = "Aaron", Station = "Emotion 98.3", DurationSeconds = 190 },
            ],
        };

        var catalog = OnDemandCatalog.Build([st]);
        Assert.Equal(2, catalog.AllSongs.Count);
        var sorted = OnDemandCatalog.FilterAndSort(catalog.AllSongs, query: null, MusicSortField.Artist);
        Assert.Equal("Aaron", sorted[0].Artist);

        var podStore = new PodcastPositionStore();
        var ep = new RadioTrackEntry { BaseOffset = 99, StreamIndex = 0, DurationSeconds = 600 };
        podStore.SetPosition(ep, 120.0);
        Assert.Equal(120.0, podStore.GetResumePosition(ep));
        Assert.Equal(105.0, PodcastPositionStore.ClampJump(120.0, PodcastPositionStore.JumpBackSeconds, 600.0));
        Assert.Equal(150.0, PodcastPositionStore.ClampJump(120.0, PodcastPositionStore.JumpForwardSeconds, 600.0));
    }

    [Fact]
    public void AwcPackWriterAndReader_RoundTripBinaryFormat()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"awc_pack_{Guid.NewGuid():N}.radiopak");
        try
        {
            byte[] payload = [0x4F, 0x67, 0x67, 0x53, 0x01, 0x02, 0x03, 0x04];
            using (var w = new AwcPackWriter(tmp))
            {
                w.AddEntry("track_0.opus", payload);
                w.Finish(new Dictionary<string, object?>
                {
                    ["station"] = "Flash FM",
                    ["signature"] = "sig-v1-test",
                });
            }

            Assert.Equal("sig-v1-test", AwcPackReader.TryReadSignature(tmp));
            using var r = new AwcPackReader(tmp);
            Assert.Equal("sig-v1-test", r.Signature);
            Assert.Equal(payload, r.ReadEntryBytes("track_0.opus"));
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void ScoreEngine_LoadCache_ParsesLegacyPartsAndCopyTuples()
    {
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"awc_score_{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tmpRoot, Path.Combine(tmpRoot, "legacy"));
            Directory.CreateDirectory(paths.CacheDir);
            string json = """
            {
              "path": "D:\\Game\\audio.rpf",
              "pieces": [
                {
                  "id": "p1", "group": "open_world", "sub": "amb", "title": "Piece One", "name": "ow_p1", "sec": 42.5, "bpm": null,
                  "parts": [
                    { "sec": 42.5, "clips": [[1000, 2000, 0, 2, 48000, "drums", 0, 0, 0, 0, 305419896]] }
                  ]
                },
                {
                  "id": "p2", "group": "places", "sub": "club", "title": "Place Track", "name": "pl_1", "sec": 49.49, "bpm": 120,
                  "copy": [
                    { "n": 3257, "name": "audio_3257", "base": 6753468416, "length": 852080, "streams": [{ "i": 0, "id": 330903399, "ch": 2, "sec": 49.49 }] },
                    0
                  ]
                },
                {
                  "id": "p3", "group": "menu", "sub": "pause", "title": "Menu Theme", "name": "mn_1", "sec": 180.0, "bpm": null,
                  "copy": [
                    {
                      "n": 6769, "name": "audio_6769", "base": 28227305472, "length": 66374416,
                      "streams": [
                        { "i": 0, "id": 111, "ch": 2, "sec": 180.0 },
                        { "i": 1, "id": 222, "ch": 2, "sec": 180.0 },
                        { "i": 2, "id": 333, "ch": 2, "sec": 180.0 }
                      ]
                    },
                    [0, 2]
                  ]
                }
              ]
            }
            """;
            File.WriteAllText(paths.ScoreCacheFile, json);

            var doc = ScoreEngine.LoadCache(paths);
            Assert.Equal("D:\\Game\\audio.rpf", doc.ArchivePath);
            Assert.Equal(3, doc.Pieces.Count);

            Assert.Single(doc.Pieces[0].Stems);
            Assert.Equal("12345678", doc.Pieces[0].Stems[0].StreamIdHex);
            Assert.Equal("drums", doc.Pieces[0].Stems[0].StemName);

            Assert.True(doc.Pieces[1].IsDirectCopy);
            Assert.Single(doc.Pieces[1].Stems);
            Assert.Equal(6753468416, doc.Pieces[1].Stems[0].BaseOffset);
            Assert.Equal(0, doc.Pieces[1].Stems[0].StreamIndex);

            Assert.True(doc.Pieces[2].IsDirectCopy);
            Assert.Equal(2, doc.Pieces[2].Stems.Count);
            Assert.Equal(0, doc.Pieces[2].Stems[0].StreamIndex);
            Assert.Equal(2, doc.Pieces[2].Stems[1].StreamIndex);
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true);
        }
    }

    [Fact]
    public void GameConfigReader_ResolveStreamIds_HandlesPrefixedAndDottedNames()
    {
        uint id1 = Joaat.Hash("SymphonyFM_Prokofiev_Suite") & RageConstants.StreamIdMask;
        uint id2 = Joaat.Hash("flash_fm_track") & RageConstants.StreamIdMask;
        var wanted = new HashSet<uint> { id1, id2 };

        var resolved = GameConfigReader.ResolveStreamIds(
            ["d&SymphonyFM_Prokofiev_Suite", "Core.Audio.flash_fm_track"],
            wanted);

        Assert.Equal(2, resolved.Count);
        Assert.Equal("Symphonyfm Prokofiev Suite", resolved[id1]);
        Assert.Equal("Flash FM Track", resolved[id2]);
    }
}
