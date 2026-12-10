using Awc.Core.Json;
using Awc.Core.Score;
using Awc.Core.Storage;
using Xunit;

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
        // Python json.dumps(clip, separators=(",", ":")) for the 15-element clip entry.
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
            "[100,200,300,2,1,\"DRUMS\",0.0,0,0,250,305419896,2,4096,12345678,0]",
            PythonJson.DumpCompact(clip.ToList()));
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
                "{\"v\":10,\"path\":\"/x/audio.rpf\",\"size\":123,\"mtime\":456,\"pieces\":[{\"id\":\"x\",\"name\":\"OWM_AA\",\"group\":\"openworld\",\"sub\":\"AA\",\"title\":\"Theme\",\"bpm\":120.0,\"sec\":45.2,\"parts\":[{\"sec\":45.2,\"clips\":[[100,200,300,2,1,\"DRUMS\",0.0,0,0,250,305419896,2,4096,12345678,0]],\"listed\":[\"BASS\",\"DRUMS\"]}]}]}");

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