using Awc.Core.Storage;

namespace Awc.Core.Games;

public enum ScriptMusicAction
{
    Trigger,
    Prepare,
    Cancel,
}

public sealed record ScriptMusicCall(ScriptMusicAction Action, uint Hash, int Offset);

public sealed record MatchedMusicEvent(uint Hash, string EventName, string Subgroup);

public sealed class BranchPreset
{
    public string Label { get; set; } = string.Empty;
    public List<string> Items { get; set; } = [];
}

public sealed class MissionScriptEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Format { get; set; } = "unknown";
    public string FilePath { get; set; } = string.Empty;
    public int CallSites { get; set; }
    public int PrepareCount { get; set; }
    public int CancelCount { get; set; }
    public List<ScriptMusicCall> OrderedCalls { get; set; } = [];
    public List<uint> Hashes { get; set; } = [];
    public List<MatchedMusicEvent> MatchedEvents { get; set; } = [];
    public string ScoreSubgroup { get; set; } = string.Empty;
    public List<BranchPreset> Branches { get; set; } = [];
}

public sealed class MissionScanResult
{
    public int SchemaVersion { get; set; } = NextJson.CurrentSchemaVersion;
    public string ScriptsDir { get; set; } = string.Empty;
    public string NamesPath { get; set; } = string.Empty;
    public int MatchedCount { get; set; }
    public int SubgroupCount { get; set; }
    public List<MissionScriptEntry> Missions { get; set; } = [];
}
