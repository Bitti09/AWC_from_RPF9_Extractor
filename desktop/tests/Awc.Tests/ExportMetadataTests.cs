using Awc.Audio;
using Awc.Plugin.Rage.Metadata;
using Awc.Plugin.Rage.Score;
using Xunit;

namespace Awc.Tests;

public sealed class ExportMetadataTests
{
    [Fact]
    public void SafeFileName_MatchesPython()
    {
        // awc_names.safe_filename / awc_score_ui.safe
        Assert.Equal("a_b_c_d", ExportHelpers.SafeFileName("a<b>c:d"));
        Assert.Equal("track", ExportHelpers.SafeFileName(""));
        Assert.Equal("track", ExportHelpers.SafeFileName(null));
        Assert.Equal("name", ExportHelpers.SafeFileName(" name. "));
        Assert.Equal(new string('x', 120), ExportHelpers.SafeFileName(new string('x', 200)));
    }

    [Fact]
    public void SafeStem_MatchesPythonScoreSafeStem()
    {
        // awc_score._safe_stem: same as safe_filename but capped at 60 chars
        Assert.Equal("STEM", ExportHelpers.SafeStem(""));
        Assert.Equal(new string('y', 60), ExportHelpers.SafeStem(new string('y', 100)));
    }

    [Fact]
    public void MakeTags_MatchesPythonNamesMakeTags()
    {
        // awc_names.make_tags({"title": t, "artist": a, "station": s}, station, number)
        var tags = NameStore.MakeTags(new TrackRecord { Title = "T", Artist = "A", Station = "S" }, "Fallback", 3);
        Assert.Equal("T", tags["TITLE"]);
        Assert.Equal("A", tags["ARTIST"]);
        Assert.Equal("S", tags["ALBUM"]);
        Assert.Equal("3", tags["TRACKNUMBER"]);

        var noStation = NameStore.MakeTags(new TrackRecord { Title = "T" }, "Fallback", 0);
        Assert.Equal("Fallback", noStation["ALBUM"]);
        Assert.False(noStation.ContainsKey("TRACKNUMBER"));

        var empty = NameStore.MakeTags(null, "", 0);
        Assert.Empty(empty);
    }

    [Fact]
    public void BuildFfMetadata_MatchesAwcMissionChapters()
    {
        // awc_mission.render_mix: ;FFMETADATA1, title/album, [CHAPTER] TIMEBASE=1/1000 START/END/title
        string meta = FfmpegLocator.BuildFfMetadata(
            new Dictionary<string, string> { ["title"] = "A — B", ["album"] = "Sub" },
            [
                new FfmpegLocator.FfmpegChapter(0.0, 2.0, "Pause (BPM Transition)"),
                new FfmpegLocator.FfmpegChapter(2.0, 4.5, "Piece"),
            ]);
        string[] lines = meta.Split('\n');
        Assert.Equal(";FFMETADATA1", lines[0]);
        Assert.Equal("title=A — B", lines[1]);
        Assert.Equal("album=Sub", lines[2]);
        Assert.Equal("[CHAPTER]", lines[3]);
        Assert.Equal("TIMEBASE=1/1000", lines[4]);
        Assert.Equal("START=0", lines[5]);
        Assert.Equal("END=2000", lines[6]);
        Assert.Equal("title=Pause (BPM Transition)", lines[7]);
        Assert.Equal("START=2000", lines[10]);
        Assert.Equal("END=4500", lines[11]);
    }

    [Fact]
    public void ScoreGroupName_MatchesPythonGroupNames()
    {
        // awc_score_ui.group_name = tr("score_" + group)
        Assert.Equal("Open world", ScoreEngine.GroupName("openworld"));
        Assert.Equal("Missions", ScoreEngine.GroupName("mission"));
        Assert.Equal("Compounds", ScoreEngine.GroupName("compound"));
        Assert.Equal("Activities", ScoreEngine.GroupName("activity"));
        Assert.Equal("Music in places", ScoreEngine.GroupName("places"));
        Assert.Equal("Menu and loading screens", ScoreEngine.GroupName("menu"));
    }
}