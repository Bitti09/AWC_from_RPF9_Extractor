using Awc.Audio;
using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Hashing;
using Awc.Core.Json;
using Awc.Plugin.Rage.Score;
using Awc.Core.Storage;
using Xunit;
using Awc.Plugin.Rage.Audio;

namespace Awc.Tests;

/// <summary>
/// Score catalog builder parity tests. Expected values were produced by the Python source of truth
/// (<c>extractor/awc_score.py</c> via <c>python3</c>); the signature hashes are
/// <c>sha1(json.dumps(key).encode()).hexdigest()[:20]</c> over the Python key structures.
/// </summary>
public sealed class ScoreCatalogTests
{
    [Theory]
    [InlineData(new[] { "a", "THE", "hit", "123", "IV" }, "A The Hit 123 IV")]
    [InlineData(new[] { "OWM", "AA", "AMBIENT" }, "OWM AA Ambient")]
    public void Pretty_MatchesPython(IEnumerable<string> tokens, string expected)
    {
        Assert.Equal(expected, ScoreCatalogBuilder.Pretty(tokens));
    }

    [Theory]
    [InlineData("OWM_AA_AMBIENT_1", true, "openworld", "AA", "Ambient 1")]
    [InlineData("OWM_MIS_2", true, "openworld", "MIS", "2")]
    [InlineData("OWM_0M_TEST_A", true, "openworld", "OM Test", "Theme")]
    [InlineData("KILLINGSPREE_EXT", true, "openworld", "Events", "Killingspree EXT")]
    [InlineData("OWM_AA", true, "openworld", "AA", "Theme")]
    [InlineData("OWM_A_MIS_2", true, "openworld", "A MIS", "2")]
    [InlineData("FA_OWM_AA_X", true, "openworld", "Events", "FA OWM AA X")]
    [InlineData("ROB_BANK_A", false, "mission", "ROB Bank", "Theme")]
    [InlineData("ESCORT_TRUCK", false, "mission", "Escort", "Truck")]
    [InlineData("ROBBERY2_RST", false, "mission", "ROBBERY2", "RST")]
    [InlineData("MEDITATION_1_A", false, "activity", "Meditation", "1")]
    [InlineData("DRN_RACE_2_B", false, "activity", "Drone Race", "2 B")]
    [InlineData("SOMECOMPOUND_A", false, "compound", "Somecompound", "Theme")]
    [InlineData("X_CMPND_A", false, "compound", "X Cmpnd", "Theme")]
    [InlineData("ALERT_B", false, "mission", "Alert", "B")]
    [InlineData("ESCAPE2", false, "mission", "ESCAPE2", "Theme")]
    [InlineData("MIS_LAX_2_TAIL", false, "mission", "MIS LAX", "2 Tail")]
    public void Classify_MatchesPython(string name, bool openWorld, string group, string sub, string title)
    {
        Assert.Equal((group, sub, title), ScoreCatalogBuilder.Classify(name, openWorld));
    }

    [Fact]
    public void SignatureHash_MatchesPythonJsonDumps()
    {
        // Python: [[45.2, [[100, 1, 0.0, 0]], ["DRUMS", "BASS"]]] -> 3f6d8a713603ee2b92b0
        var key = new List<object>
        {
            new List<object> { 45.2, new List<object> { new List<object> { new PyInt(100), 1, 0.0, new PyInt(0) } }, new List<string> { "DRUMS", "BASS" } },
        };
        string sig = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(PythonJson.Dump(key))))
            .ToLowerInvariant()[..20];
        Assert.Equal("3f6d8a713603ee2b92b0", sig);
    }

    [Fact]
    public void SignatureHash_MixedIntFloatUntil_MatchesPython()
    {
        // Python: [[45.2, [[100, 1, 0.0, 0]], ["DRUMS", "BASS"]], [12.0, [[100, 0, 0.5, 2.5], [300, 1, 1.25, 0]], ["BASS"]]]
        //         -> 01bfed44bafe80b2d4f0
        var key = new List<object>
        {
            new List<object> { 45.2, new List<object> { new List<object> { new PyInt(100), 1, 0.0, new PyInt(0) } }, new List<string> { "DRUMS", "BASS" } },
            new List<object> { 12.0, new List<object>
            {
                new List<object> { new PyInt(100), 0, 0.5, 2.5 },
                new List<object> { new PyInt(300), 1, 1.25, new PyInt(0) },
            }, new List<string> { "BASS" } },
        };
        string sig = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(PythonJson.Dump(key))))
            .ToLowerInvariant()[..20];
        Assert.Equal("01bfed44bafe80b2d4f0", sig);
    }

    [Fact]
    public void ClipEntry_SerializesLikePythonScoreJson()
    {
        // Python json.dumps(clip, separators=(",", ":")) for the clip entry plus the SparkIV stem gain at index 15.
        var clip = new ScoreCatalogBuilder.ClipEntry
        {
            Pos = 100,
            Size = 200,
            Frames = 300,
            Channels = 2,
            Loop = true,
            Stem = "DRUMS",
            From = 0.0,
            Until = 0,
            FadeIn = 0,
            FadeOut = 250,
            Sid = 305419896,
            Snum = 2,
            BankAt = 4096,
            BankHash = 12345678,
            Headroom = 0,
        };
        Assert.Equal(
            "[100,200,300,2,1,\"DRUMS\",0.0,0,0,250,305419896,2,4096,12345678,0,1.0,-1,0,0]",
            PythonJson.DumpCompact(clip.ToList()));
    }

    [Theory]
    [InlineData(1.0, 1.875, 1.875)]
    [InlineData(1.875, 1.875, 1.875)]
    [InlineData(1.9, 1.875, 3.75)]
    [InlineData(0.5, 1.875, 1.875)]
    [InlineData(52.0, 2.0083682, 52.217570)]
    public void RoundUpToBar_LandsOnTheBarGrid(double natural, double secondsPerBar, double expected)
    {
        Assert.Equal(expected, ScoreCatalogBuilder.RoundUpToBar(natural, secondsPerBar), 5);
    }

    [Fact]
    public void SplitRunIn_CutsTheRunInAndKeepsItsLast20ms()
    {
        const int trackFrames = 96_000;       // 2 s
        const int runInFrames = 2_345;        // a longer run-in than the usual 1,920
        var pcm = new float[(runInFrames + trackFrames) * 2];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = i;

        var runIn = ScoreClipAudio.SplitRunIn(ref pcm, trackFrames);

        Assert.NotNull(runIn);
        Assert.Equal(trackFrames * 2, pcm.Length);
        Assert.Equal((float)(runInFrames * 2), pcm[0]);                  // the track starts at the run-in's end
        Assert.Equal(960 * 2, runIn!.Length);                            // the last 20 ms before the track
        Assert.Equal(pcm[0] - 1f, runIn[^1]);                            // and it is the sample just before it
    }

    [Fact]
    public void SplitRunIn_WithoutARunInTrimsFromTheFront()
    {
        var pcm = new float[1_000 * 2];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = i;

        var runIn = ScoreClipAudio.SplitRunIn(ref pcm, 800);

        Assert.Null(runIn);
        Assert.Equal(800 * 2, pcm.Length);
        Assert.Equal(0f, pcm[0]);
    }

    [Fact]
    public void LoopPhase_PlaysAnIntroOnceThenFromTheLoopStart()
    {
        var clip = new ScoreClip { IsLoop = true, LoopStart = 12_000 };
        const int frames = 48_000;

        Assert.Equal(0, ScoreTimelineDataProvider.LoopPhase(clip, 0, frames, 12_000));
        Assert.Equal(47_999, ScoreTimelineDataProvider.LoopPhase(clip, 47_999, frames, 12_000));
        Assert.Equal(12_000, ScoreTimelineDataProvider.LoopPhase(clip, frames, frames, 12_000));
        Assert.Equal(12_001, ScoreTimelineDataProvider.LoopPhase(clip, frames + 1, frames, 12_000));
        Assert.Equal(12_000, ScoreTimelineDataProvider.LoopPhase(clip, frames + (frames - 12_000), frames, 12_000));
    }

    [Fact]
    public void Timeline_MergesContiguousLoopingClips()
    {
        static ScoreCatalogBuilder.ClipEntry LoopClip() => new()
        {
            Pos = 1000,
            Size = 200,
            Frames = 48000,
            Channels = 2,
            Loop = true,
            Stem = "DRUMS",
            From = 0.0,
            Until = 0,
        };

        var parts = new List<ScoreCatalogBuilder.PartDataForTest>
        {
            new() { Sec = 10.0, Clips = [LoopClip()] },
            new() { Sec = 5.0, Clips = [LoopClip()] },
        };
        var (merged, total) = ScoreCatalogBuilder.Timeline(parts);
        Assert.Single(merged);
        Assert.Equal(0.0, merged[0].Begin);
        Assert.Equal(15.0, merged[0].Length);
        Assert.Equal(15.0, total);
    }

    [Fact]
    public void Timeline_OneShotClipStopsAtLaterSectionOnSameStem()
    {
        var oneShot = new ScoreCatalogBuilder.ClipEntry
        {
            Pos = 2000,
            Size = 200,
            Frames = 48000, // 1 s
            Channels = 2,
            Loop = false,
            Stem = "BASS",
            From = 0.5,
            Until = 0,
        };
        var later = new ScoreCatalogBuilder.ClipEntry
        {
            Pos = 3000,
            Size = 200,
            Frames = 48000,
            Channels = 2,
            Loop = true,
            Stem = "BASS",
            From = 2.0,
            Until = 0,
        };
        var parts = new List<ScoreCatalogBuilder.PartDataForTest>
        {
            new() { Sec = 10.0, Clips = [oneShot] },
            new() { Sec = 4.0, Clips = [later] },
        };
        var (merged, total) = ScoreCatalogBuilder.Timeline(parts);
        Assert.Equal(2, merged.Count);
        Assert.Equal(0.5, merged[0].Begin);
        Assert.Equal(1.0, merged[0].Length); // its ring-out is cut by the later BASS clip at 12.0
        Assert.Equal(12.0, merged[1].Begin);
        Assert.Equal(2.0, merged[1].Length); // the loop fills its section
        Assert.Equal(14.0, total);
    }

    [Fact]
    public void OpenViStrings_ImportsAudioNamesAndResolvesStreamIds()
    {
        string root = Path.Combine(Path.GetTempPath(), $"awc_openvi_{Guid.NewGuid():N}");
        string next = Path.Combine(root, "AWC-Tool-next");
        string legacy = Path.Combine(root, "AWC-Tool");
        try
        {
            Directory.CreateDirectory(root);
            string audio = Path.Combine(root, "audio.txt");
            File.WriteAllText(audio,
                "# GTA6-StringsDatabase by OpenVI-CE | file names | audio\n" +
                "0748_drunk_male_white_all_01.awc\n");

            var paths = new AppPaths(next, legacy);
            int count = OpenViStrings.Import(audio, paths);
            Assert.True(count >= 2);
            Assert.True(File.Exists(paths.OpenViNamesFile));

            uint id = Joaat.Hash("0748_drunk_male_white_all_01");
            Assert.Equal("0748_drunk_male_white_all_01", OpenViStrings.Resolve(id));

            OpenViStrings.Load(paths);
            Assert.Equal("0748_drunk_male_white_all_01", OpenViStrings.Resolve(id));
        }
        finally
        {
            OpenViStrings.Load(new AppPaths(Path.Combine(root, "none"), Path.Combine(root, "none2")));
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MetaFile_RejectsMalformedConfigBlocks()
    {
        Assert.Throws<InvalidDataException>(() => new Awc.Plugin.Rage.GameData.MetaFile(new byte[16]));

        var bad = new byte[64];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(8), Awc.Plugin.Rage.GameData.MetaFile.Magic);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(4), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => new Awc.Plugin.Rage.GameData.MetaFile(bad));
    }

    [Fact]
    public void LoadCache_ReadsTheMusicModelNextToThePieces()
    {
        string root = Path.Combine(Path.GetTempPath(), $"awc_music_{Guid.NewGuid():N}");
        string next = Path.Combine(root, "AWC-Tool-next");
        string legacy = Path.Combine(root, "AWC-Tool");
        try
        {
            Directory.CreateDirectory(Path.Combine(next, "cache"));
            File.WriteAllText(
                Path.Combine(next, "cache", "score.json"),
                "{\"v\":16,\"path\":\"/x/audio.rpf\",\"size\":123,\"mtime\":456," +
                "\"pieces\":[{\"id\":\"x\",\"name\":\"OWM_AA\",\"group\":\"openworld\",\"sub\":\"AA\",\"title\":\"Theme\",\"bpm\":120.0,\"sec\":4.0,\"parts\":[{\"sec\":4.0,\"bpm\":120.0,\"bb\":4,\"clips\":[[100,200,300,2,1,\"DRUMS\",0.0,0,0,250,305419896,2,4096,12345678,0,1.0,-1,0]],\"listed\":[\"DRUMS\"]}]}]," +
                "\"music\":{\"scores\":[{\"p\":1,\"n\":\"S\",\"stems\":[{\"k\":7,\"n\":\"DRUMS\",\"p\":\"\",\"db\":0.0}]," +
                "\"sections\":[{\"k\":10,\"num\":1,\"n\":\"A\",\"bpm\":120.0,\"bb\":4,\"f\":null,\"clips\":[[100,200,300,2,1,\"DRUMS\",0.0,0,0,250,305419896,2,4096,12345678,0,1.0,-1,0]]}]," +
                "\"events\":[[\"A\",1]]}],\"sets\":[[99,7,8]],\"syncs\":[[124,4,1]]}}");

            var doc = ScoreEngine.LoadCache(new AppPaths(next, legacy));
            Assert.Single(doc.Pieces);
            var score = Assert.Single(doc.Music.Scores);
            var section = Assert.Single(score.Sections);
            Assert.Equal(10u, section.Key);
            Assert.Equal("A", section.Title);
            Assert.NotNull(doc.Music.SectionOf(10));
            Assert.NotNull(doc.Music.SyncOf(124));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PartsOf_UsesTheSectionFollowAndFillsALoopToTheBar()
    {
        var score = new MusicScoreDef { Project = 1, Name = "test" };
        var first = new ScoreSectionDef { Key = 10, Number = 1, Name = "A", Bpm = 120, BeatsPerBar = 4 };
        var second = new ScoreSectionDef { Key = 20, Number = 2, Name = "B", Bpm = 120, BeatsPerBar = 4 };
        var loop = new ScoreClip { Pos = 1, Size = 1, Frames = 100_800, IsLoop = true, StemName = "DRUMS" }; // 2.1 s
        second.Clips.Add(loop);
        first.Follow = second;
        first.FollowBeats = 8; // 4 s at 120 BPM (2 bars)
        second.Score = score;
        first.Score = score;
        score.Sections.Add(first);
        score.Sections.Add(second);

        var parts = ScoreEngine.PartsOf(score);
        Assert.Equal(2, parts.Count);
        Assert.Equal(4.0, parts[0].DurationSeconds, 4);
        Assert.Equal(1, parts[0].FollowIndex);
        Assert.Equal(4.0, parts[1].DurationSeconds, 4); // 2.1 s of loop filled to 2 bars
    }

    [Fact]
    public void LoadCache_ParsesPythonScoreJson()
    {
        string root = Path.Combine(Path.GetTempPath(), $"awc_score_{Guid.NewGuid():N}");
        string next = Path.Combine(root, "AWC-Tool-next");
        string legacy = Path.Combine(root, "AWC-Tool");
        try
        {
            Directory.CreateDirectory(Path.Combine(next, "cache"));
            File.WriteAllText(
                Path.Combine(next, "cache", "score.json"),
                "{\"v\":12,\"path\":\"/x/audio.rpf\",\"size\":123,\"mtime\":456,\"pieces\":[{\"id\":\"x\",\"name\":\"OWM_AA\",\"group\":\"openworld\",\"sub\":\"AA\",\"title\":\"Theme\",\"bpm\":120.0,\"sec\":45.2,\"parts\":[{\"sec\":45.2,\"bb\":4,\"clips\":[[100,200,300,2,1,\"DRUMS\",0.0,0,0,250,305419896,2,4096,12345678,0,0.89125,4800,0]],\"listed\":[\"BASS\",\"DRUMS\"]}]}]}");

            var doc = ScoreEngine.LoadCache(new AppPaths(next, legacy));
            var piece = Assert.Single(doc.Pieces);
            Assert.Equal("x", piece.Id);
            Assert.Equal("openworld", piece.Group);
            Assert.Equal("AA", piece.Subgroup);
            Assert.Equal("Theme", piece.Title);
            Assert.Equal("OWM_AA", piece.Name);
            Assert.Equal(45.2, piece.DurationSeconds);
            Assert.Equal(120.0, piece.Bpm);
            Assert.Equal(1, piece.PartCount);

            var clip = Assert.Single(Assert.Single(piece.Parts).Clips);
            Assert.Equal(100, clip.Pos);
            Assert.Equal(200, clip.Size);
            Assert.Equal(300, clip.Frames);
            Assert.True(clip.IsLoop);
            Assert.Equal("DRUMS", clip.StemName);
            Assert.Equal(250, clip.FadeOutMs);
            Assert.Equal(305419896u, clip.StreamId);
            Assert.Equal(2, clip.StreamNumber);
            Assert.Equal(4096, clip.BankAt);
            Assert.Equal(12345678u, clip.BankHash);
            Assert.Equal(4, Assert.Single(piece.Parts).BeatsPerBar);
            Assert.Equal(0.89125f, clip.StemGain, 5);
            Assert.Equal(4800, clip.LoopStart);

            var stem = Assert.Single(piece.Stems);
            Assert.Equal(100, stem.BaseOffset);
            Assert.Equal(200, stem.Length);
            Assert.Equal(300 / 48000.0, stem.DurationSeconds);
            Assert.Equal("12345678", stem.StreamIdHex);
            Assert.Equal("0x1000", stem.BankName);
            Assert.Equal("00BC614E", stem.BankHash);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
