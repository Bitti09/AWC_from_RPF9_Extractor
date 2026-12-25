using Awc.Core.Storage;

namespace Awc.Core.Games;

/// <summary>One placed clip entry inside a <see cref="ScorePart"/>.</summary>
public sealed class ScoreClip
{
    public long Pos { get; set; }
    public long Size { get; set; }
    public long Frames { get; set; }
    public int Channels { get; set; } = 2;
    public bool IsLoop { get; set; }
    public string StemName { get; set; } = string.Empty;
    public double FromSeconds { get; set; }
    public double UntilSeconds { get; set; }
    public int FadeInMs { get; set; }
    public int FadeOutMs { get; set; }
    public uint StreamId { get; set; }
    public int? StreamNumber { get; set; }
    public long? BankAt { get; set; }
    public uint? BankHash { get; set; }
    public short Headroom { get; set; }
    public float StemGain { get; set; } = 1.0f;
    public long LoopStart { get; set; } = -1;
    public uint Handle { get; set; }
    public uint ClipHash { get; set; }
}

public sealed class ScorePart
{
    public string Name { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    public double Bpm { get; set; }
    public int BeatsPerBar { get; set; } = 4;
    public int FollowIndex { get; set; } = -1;
    public List<ScoreClip> Clips { get; set; } = [];
}

public sealed record PlacedScoreClip(double BeginSeconds, double LengthSeconds, ScoreClip Clip);

/// <summary>A single audio stem/layer belonging to an interactive Score piece.</summary>
public sealed class ScoreStemInfo
{
    public int? Number { get; set; }
    public string StreamIdHex { get; set; } = string.Empty;
    public string StemName { get; set; } = string.Empty;
    public int Channels { get; set; } = 2;
    public string ChannelsLabel => Channels == 1 ? "Mono" : "Stereo";
    public double DurationSeconds { get; set; }
    public string DurationText
    {
        get
        {
            int s = Math.Max(0, (int)Math.Round(DurationSeconds));
            return $"{s / 60}:{s % 60:D2}";
        }
    }
    public string BankName { get; set; } = string.Empty;
    public string BankHash { get; set; } = string.Empty;
    public long BaseOffset { get; set; }
    public long Length { get; set; }
    public int StreamIndex { get; set; }
    public bool IsRawBankStream { get; set; }
    public short Headroom { get; set; }
}

/// <summary>An interactive Score piece.</summary>
public sealed class ScorePiece
{
    public string Id { get; set; } = string.Empty;
    public string Group { get; set; } = "openworld";
    public string Subgroup { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public uint Project { get; set; }
    public double DurationSeconds { get; set; }
    public string DurationText
    {
        get
        {
            int s = Math.Max(0, (int)Math.Round(DurationSeconds));
            return $"{s / 60}:{s % 60:D2}";
        }
    }
    public double Bpm { get; set; }
    public int PartCount { get; set; }
    public bool IsDirectCopy { get; set; }
    public List<ScorePart> Parts { get; set; } = [];
    public List<ScoreStemInfo> Stems { get; set; } = [];
}

public sealed class ScoreStemDef
{
    public uint Key { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Parent { get; set; } = string.Empty;
    public float VolumeDb { get; set; }
}

public sealed class ScoreSectionDef
{
    public uint Key { get; set; }
    public int Number { get; set; }
    public string Name { get; set; } = string.Empty;
    public double Bpm { get; set; }
    public int BeatsPerBar { get; set; } = 4;
    public uint FollowKey { get; set; }
    public double FollowBeats { get; set; }
    public List<ScoreClip> Clips { get; set; } = [];
    public MusicScoreDef? Score { get; set; }
    public ScoreSectionDef? Follow { get; set; }
    public List<string> Events { get; } = [];
    public string Title => Events.Count > 0 ? Events[0] : (string.IsNullOrEmpty(Name) ? $"#{Number}" : Name);
    public override string ToString() => Title;
}

public sealed class MusicScoreDef
{
    public uint Project { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<ScoreStemDef> Stems { get; set; } = [];
    public List<ScoreSectionDef> Sections { get; set; } = [];
    public List<(string Name, int Number)> Events { get; set; } = [];
    public override string ToString() => Name;
}

/// <summary>The score as sections and events (live player pads and story targets).</summary>
public sealed class MusicModel
{
    public List<MusicScoreDef> Scores { get; } = [];
    public Dictionary<uint, ScoreSectionDef> ByKey { get; } = [];
    public Dictionary<uint, ScoreClip> ByHandle { get; } = [];
    public Dictionary<uint, uint[]> Sets { get; } = [];
    public Dictionary<uint, (int Cycle, int At)> Syncs { get; } = [];
    public ScoreSectionDef? SectionOf(uint key) => ByKey.TryGetValue(key, out var s) ? s : null;
    public (int Cycle, int At)? SyncOf(uint key) => Syncs.TryGetValue(key, out var s) ? s : null;
    public ScoreClip? ClipOfHandle(uint handle) => ByHandle.TryGetValue(handle, out var c) ? c : null;

    public IReadOnlyCollection<uint>? HandlesOfSet(uint key)
    {
        if (!Sets.ContainsKey(key)) return null;
        var result = new HashSet<uint>();
        var todo = new Stack<uint>();
        var seen = new HashSet<uint>();
        todo.Push(key);
        while (todo.Count > 0)
        {
            uint k = todo.Pop();
            if (!seen.Add(k)) continue;
            if (Sets.TryGetValue(k, out var members))
            {
                foreach (var m in members) todo.Push(m);
            }
            else
            {
                result.Add(k);
            }
        }

        return result;
    }
}

public sealed class ScoreCacheDocument
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string ArchivePath { get; set; } = string.Empty;
    public List<ScorePiece> Pieces { get; set; } = [];
    public MusicModel Music { get; set; } = new();
}

public sealed record ScoreStoryItem(uint Key, IReadOnlyList<uint> Stages, IReadOnlyList<uint> SectionKeys, object NativeEvent);

public sealed record ScoreStoryOutcome(uint SectionKey, IReadOnlyList<string> Why, int SyncCycle, int SyncAt);

/// <summary>Optional story-event loader for the interactive live score window.</summary>
public interface IScoreStoryProvider
{
    IReadOnlyList<ScoreStoryItem> LoadStory(string path, MusicModel model, Action<string>? status = null);
    IReadOnlyList<ScoreStoryOutcome> EvaluateOutcomes(ScoreStoryItem item, Func<uint, bool> hasPlayed, uint lastSectionKey);
    List<ScorePart> PartsOf(MusicScoreDef score, IReadOnlyList<ScoreSectionDef>? sections = null);
}
