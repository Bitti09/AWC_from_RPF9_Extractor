using System.Collections.ObjectModel;
using Avalonia.Threading;
using Awc.Audio;
using Awc.Tool.App.Controls;
using Awc.Core.Games;
using Awc.Core;
using Awc.Plugin.Rage.Config;
using Awc.Plugin.Rage.Containers;
using Awc.Core.Localization;
using Awc.Plugin.Rage.Metadata;
using Awc.Plugin.Rage.Mission;
using Awc.Plugin.Rage.Rpf;
using Awc.Plugin.Rage.GameData;
using Awc.Plugin.Rage.Score;
using Awc.Core.Storage;
using Awc.Plugin.Rage.Textures;
using Awc.Core.Packs;
using Awc.Plugin.Rage.Radio;
using Awc.Radio.Engine.Radio;
using Awc.UI.Common.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SoundFlow.Interfaces;
using Awc.Core.Audio;
using Awc.Plugin.Rage;
using Awc.Plugin.Rage.Audio;

namespace Awc.Tool.App.ViewModels;

public sealed record ToolDebugRow(string Label, string Value);

/// <summary>One row of the stream info drawer's marker table (plan section 6).</summary>
public sealed record StreamMarkerRow(string Name, string Value, string Seconds);

/// <summary>One row of the stream info drawer's chunk-map table.</summary>
public sealed record StreamChunkRow(string Tag, string Offset, string Size)
{
    public string Display => $"{Tag}  offset {Offset}  {Size} B";
}

/// <summary>One raw chunk row (0x36 / 0xB2 / 0x5C) with a hex preview.</summary>
public sealed record StreamRawChunkRow(string Tag, string Size, string Hex)
{
    public string Display => $"{Tag}  {Size}  {Hex}";
}

/// <summary>
/// Everything the stream info drawer shows for the selected stream (plan section 6): codec,
/// channels, rate, samples/duration, headroom (dB), peak, loop points, play range, all markers,
/// the raw 0xB2/0x5C payloads and the chunk map.
/// </summary>
public sealed class StreamInfoRow
{
    public string CodecText { get; init; } = string.Empty;
    public string ChannelsText { get; init; } = string.Empty;
    public string RateText { get; init; } = string.Empty;
    public string SamplesText { get; init; } = string.Empty;
    public string DurationText { get; init; } = string.Empty;
    public string HeadroomText { get; init; } = string.Empty;
    public string PeakText { get; init; } = string.Empty;
    public string LoopText { get; init; } = string.Empty;
    public string PlayText { get; init; } = string.Empty;
    public string KindText { get; init; } = string.Empty;
    public List<StreamMarkerRow> Markers { get; init; } = [];
    public List<StreamChunkRow> Chunks { get; init; } = [];
    public List<StreamRawChunkRow> RawChunks { get; init; } = [];
}

public sealed class StreamRowItem
{
    public string ContainerPath { get; init; } = string.Empty;
    public string ContainerName { get; init; } = string.Empty;
    public int? TrackId { get; init; }
    public long BaseOffset { get; init; }
    public long Length { get; init; }
    public int StreamIndex { get; init; }
    public uint StreamId { get; init; }
    public string StreamIdHex => $"{StreamId:X8}";
    public int PhysicalGroup { get; init; }
    public string StationLabel { get; set; } = string.Empty;
    public string PositionLabel { get; set; } = string.Empty;
    public string GroupLabel { get; set; } = string.Empty;
    public string ExportSubfolder { get; init; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;

    /// <summary>
    /// True when Title/Artist came from a known name (name store, radio index, advert names)
    /// rather than the synthesized "<file>_<idx>_<sid>" fallback — Python awc_tool's
    /// <c>if label and not rec: rec = {"title": label}</c> case.
    /// </summary>
    public bool HasKnownName { get; init; }
    public string Codec { get; init; } = "Opus";
    public string ChannelsLabel { get; init; } = "Stereo";

    /// <summary>Codec badge with the "needs FFmpeg" state (plan section 6).</summary>
    public string CodecBadge => Support == AwcCodecSupport.NeedsFfmpeg ? $"{Codec} ⚠FF" : Codec;

    /// <summary>"music" for a multichannel AWC, "bank" for a 0x76-based speech / score / SFX bank.</summary>
    public string Kind { get; init; } = "music";

    /// <summary>Whether this machine can play / export the codec (plan 3b).</summary>
    public AwcCodecSupport Support { get; init; } = AwcCodecSupport.Supported;
    public double DurationSeconds { get; init; }
    public string DurationText => FormatClock(DurationSeconds);
    public long SizeBytes { get; init; }
    public string SizeText => $"{SizeBytes / 1024.0 / 1024.0:F2} MB";
    public short Headroom { get; init; }

    /// <summary>Track markers of the mix: seconds, track number, and the stream id of the standalone
    /// AWC that carries that number (Python <c>AwcRef.cues</c> + <c>cue_info</c> links).</summary>
    public List<(double Seconds, int TrackId, uint LinkStreamId)> Cues { get; init; } = [];

    public static string FormatClock(double sec)
    {
        int s = Math.Max(0, (int)Math.Round(sec));
        return $"{s / 60}:{s % 60:D2}";
    }
}

public sealed partial class StreamGroupNode : ObservableObject
{
    public string Name { get; }
    public string CountText { get; }
    [ObservableProperty] private bool _isExpanded;
    public ObservableCollection<StreamRowItem> Children { get; }

    public StreamGroupNode(string name, IEnumerable<StreamRowItem> items, bool isExpanded)
    {
        Name = name;
        Children = new ObservableCollection<StreamRowItem>(items);
        double totalSec = Children.Sum(x => x.DurationSeconds);
        int s = Math.Max(0, (int)Math.Round(totalSec));
        string dur = s >= 3600 ? $"{s / 3600}:{(s % 3600) / 60:D2}:{s % 60:D2}" : $"{s / 60}:{s % 60:D2}";
        CountText = $"{Children.Count:N0} track{(Children.Count == 1 ? "" : "s")} • {dur}";
        _isExpanded = isExpanded;
    }
}

public sealed partial class ScoreGroupNode : ObservableObject
{
    public string Name { get; }
    public string SubgroupKey { get; }
    public string DurationText { get; }
    public string PiecesCountText { get; }
    public string BranchSummary { get; }
    public string ScriptName { get; }
    public bool IsTopGroup { get; }
    [ObservableProperty] private bool _isExpanded;
    public ObservableCollection<object> Children { get; }

    public ScoreGroupNode(
        string name,
        IEnumerable<object> children,
        int pieceCount,
        double totalSeconds,
        bool isTopGroup,
        bool isExpanded,
        string subgroupKey = "",
        string branchSummary = "",
        string scriptName = "")
    {
        Name = name;
        SubgroupKey = subgroupKey;
        IsTopGroup = isTopGroup;
        int s = Math.Max(0, (int)Math.Round(totalSeconds));
        DurationText = s >= 3600 ? $"{s / 3600}:{(s % 3600) / 60:D2}:{s % 60:D2}" : $"{s / 60}:{s % 60:D2}";
        PiecesCountText = $"Pieces: {pieceCount:N0}";
        BranchSummary = branchSummary;
        ScriptName = scriptName;
        Children = new ObservableCollection<object>(children);
        _isExpanded = isExpanded;
    }
}

public sealed class ScorePieceTreeRow
{
    public ScorePiece Piece { get; }
    public string Title => Piece.Title;
    public string DurationText => Piece.DurationText;
    public string BpmText => Piece.Bpm > 0 ? $"{Piece.Bpm:G}" : string.Empty;
    public string PartsText => Piece.PartCount > 0 ? Piece.PartCount.ToString() : string.Empty;
    public string InternalName => Piece.Name;
    public string ImportedName { get; }

    public ScorePieceTreeRow(ScorePiece piece, string importedName)
    {
        Piece = piece;
        ImportedName = importedName;
    }
}

public sealed partial class MissionFlowItemNode : ObservableObject
{
    public string Token { get; }
    public string Title { get; }
    public string Meta { get; }
    public double DurationSeconds { get; }
    public double Bpm { get; }
    private readonly Action<MissionFlowItemNode, bool> _onToggled;

    [ObservableProperty] private bool _isChecked;

    public MissionFlowItemNode(
        string token,
        string title,
        double durationSeconds,
        double bpm,
        bool isChecked,
        Action<MissionFlowItemNode, bool> onToggled)
    {
        Token = token;
        Title = title;
        DurationSeconds = durationSeconds;
        Bpm = bpm;
        Meta = bpm > 0
            ? $"{StreamRowItem.FormatClock(durationSeconds)} · {bpm:0.#} BPM"
            : StreamRowItem.FormatClock(durationSeconds);
        _isChecked = isChecked;
        _onToggled = onToggled;
    }

    partial void OnIsCheckedChanged(bool value) => _onToggled(this, value);
}

public sealed class ScriptCallRow
{
    public string Action { get; init; } = string.Empty;
    public int Offset { get; init; }
    public string HashHex { get; init; } = string.Empty;
    public string EventName { get; init; } = string.Empty;
}

public sealed class MissionFlowPhaseNode
{
    public string Name { get; }
    public ObservableCollection<MissionFlowItemNode> Items { get; } = [];
    public string Header => $"{Name} ({Items.Count})";

    public MissionFlowPhaseNode(string name) => Name = name;
}

public sealed partial class BranchSequenceRow : ObservableObject
{
    public string Token { get; }
    public string DisplayText { get; }
    [ObservableProperty] private bool _isPlaying;
    public string PlayingGlyph => IsPlaying ? "▶" : string.Empty;
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayingGlyph));

    public BranchSequenceRow(string token, int index = 0, double durationSeconds = 0, double bpm = 0)
    {
        Token = token;
        if (token == MissionMixEngine.SilenceToken)
        {
            DisplayText = index > 0 ? $"{index:D2}. — Pause (2.0 s) —" : "— Pause (2.0 s) —";
        }
        else if (durationSeconds > 0)
        {
            string meta = bpm > 0
                ? $"[{StreamRowItem.FormatClock(durationSeconds)} · {bpm:0.#} BPM]"
                : $"[{StreamRowItem.FormatClock(durationSeconds)}]";
            DisplayText = index > 0 ? $"{index:D2}. {meta}  {token}" : $"{meta}  {token}";
        }
        else
        {
            DisplayText = index > 0 ? $"{index:D2}. {token}" : token;
        }
    }
}

public sealed partial class StemToggleItem : ObservableObject
{
    public string Name { get; }
    public StemChannel? Channel { get; }
    public ScoreStemLane? TimelineLane { get; }

    [ObservableProperty]
    private bool _isEnabled = true;

    /// <summary>The stem's fader (linear gain on top of the mix the catalog describes).</summary>
    [ObservableProperty]
    private double _volume = 1.0;

    public StemToggleItem(string name, StemChannel? channel = null, ScoreStemLane? timelineLane = null)
    {
        Name = name;
        Channel = channel;
        TimelineLane = timelineLane;
        _volume = channel?.Gain ?? timelineLane?.Gain ?? 1.0;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (Channel is not null)
        {
            Channel.IsEnabled = value;
        }
        if (TimelineLane is not null)
        {
            TimelineLane.IsEnabled = value;
        }
    }

    partial void OnVolumeChanged(double value)
    {
        float gain = (float)Math.Clamp(value, 0.0, 4.0);
        if (Channel is not null)
        {
            Channel.Gain = gain;
        }
        if (TimelineLane is not null)
        {
            TimelineLane.Gain = gain;
        }
    }
}

public sealed partial class ToolMainViewModel : ObservableObject, IDisposable
{
    private readonly AppPaths _paths;
    private readonly ToolSettingsDto _settings;
    private readonly NativeAudioHost _audioHost = new();
    private readonly NameStore _nameStore;
    private readonly DispatcherTimer _playbackTimer;
    private CancellationTokenSource? _workCts;
    private CancellationTokenSource? _playCts;
    private ScoreCacheDocument _scoreCache = new();
    private MissionScanResult? _missionCache;
    private RpfIndex? _lastRpfIndex;
    private readonly List<StreamRowItem> _allStreams = [];
    private readonly Dictionary<int, (string Title, string Artist)> _gameTitles = [];
    private readonly HashSet<int> _itemTrackNumbers = [];

    public LocalizationProxy Loc => LocalizationProxy.Instance;

    public ObservableCollection<StreamRowItem> FilteredStreams { get; } = [];
    public ObservableCollection<StreamGroupNode> StreamTreeNodes { get; } = [];
    public ObservableCollection<ScorePiece> FilteredScorePieces { get; } = [];
    public ObservableCollection<ScoreGroupNode> ScoreTreeNodes { get; } = [];
    public ObservableCollection<ScoreStemInfo> SelectedPieceStems { get; } = [];
    public ObservableCollection<BranchPreset> ActiveBranches { get; } = [];
    public ObservableCollection<BranchSequenceRow> BranchSequenceItems { get; } = [];
    public ObservableCollection<MissionScriptEntry> MissionEntries { get; } = [];
    public ObservableCollection<MissionFlowPhaseNode> MissionFlowPhases { get; } = [];
    public ObservableCollection<ScriptCallRow> SelectedMissionCalls { get; } = [];
    [ObservableProperty] private string _scriptCallsHeader = "Script Calls (0)";
    [ObservableProperty] private FlowGraphData? _missionFlowGraph;
    [ObservableProperty] private int _flowGraphHighlightVersion;

    private void RebuildFlowGraph(MissionScriptEntry? mission)
    {
        if (mission is null || mission.Branches.Count == 0)
        {
            MissionFlowGraph = null;
            return;
        }

        var byName = _scoreCache.Pieces
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var activeSet = BranchSequenceItems
            .Select(r => r.Token)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var nodes = new List<FlowGraphNode>();
        var edges = new List<FlowGraphEdge>();
        var nodeById = new Dictionary<string, FlowGraphNode>(StringComparer.OrdinalIgnoreCase);

        FlowGraphNode AddSectionNode(string token, int col, int row, FlowNodeKind kind = FlowNodeKind.Section, bool isShared = false)
        {
            if (nodeById.TryGetValue(token, out var existing)) return existing;
            byName.TryGetValue(token, out var piece);
            string sub = piece is not null && piece.DurationSeconds > 0
                ? (piece.Bpm > 0
                    ? $"{StreamRowItem.FormatClock(piece.DurationSeconds)} · {piece.Bpm:0.#} BPM"
                    : StreamRowItem.FormatClock(piece.DurationSeconds))
                : string.Empty;
            if (piece is not null)
            {
                var allClips = piece.Parts.SelectMany(pt => pt.Clips).ToList();
                int loopClips = allClips.Count(c => c.IsLoop);
                if (loopClips > 0)
                    sub = string.IsNullOrEmpty(sub) ? $"↻ {loopClips}/{allClips.Count}" : $"{sub} · ↻";
            }
            string label = piece?.Title ?? token;
            var n = new FlowGraphNode
            {
                Id = token,
                Token = token,
                Label = label,
                SubLabel = sub,
                Kind = kind,
                IsSelected = activeSet.Contains(token),
                IsPlayable = piece is not null,
                IsShared = isShared,
                Column = col,
                Row = row,
            };
            nodes.Add(n);
            nodeById[token] = n;
            return n;
        }

        // Gather non-silence paths for each distinct branch preset (skip "All Pieces" if others exist).
        var branches = mission.Branches
            .Where(b => b.Items.Any(i => i != MissionMixEngine.SilenceToken))
            .ToList();
        var displayBranches = branches.Count > 1
            ? branches.Where(b => !b.Label.Contains("All Pieces", StringComparison.OrdinalIgnoreCase)).ToList()
            : branches;
        if (displayBranches.Count == 0) displayBranches = branches;

        var branchLists = displayBranches
            .Select(b => (b.Label, Items: b.Items.Where(i => i != MissionMixEngine.SilenceToken).ToList()))
            .ToList();

        // Find shared opening prefix across all displayed branches.
        int prefixLen = 0;
        if (branchLists.Count > 1)
        {
            int minLen = branchLists.Min(b => b.Items.Count);
            while (prefixLen < minLen &&
                   branchLists.All(b => string.Equals(b.Items[prefixLen], branchLists[0].Items[prefixLen], StringComparison.OrdinalIgnoreCase)))
            {
                prefixLen++;
            }
        }

        int col = 0;
        FlowGraphNode? lastShared = null;
        for (int i = 0; i < prefixLen; i++)
        {
            var kind = i == 0 ? FlowNodeKind.Start : FlowNodeKind.Section;
            var n = AddSectionNode(branchLists[0].Items[i], col++, 1, kind, isShared: true);
            if (lastShared is not null)
            {
                edges.Add(new FlowGraphEdge
                {
                    FromId = lastShared.Id,
                    ToId = n.Id,
                    IsHighlighted = lastShared.IsSelected && n.IsSelected,
                });
            }
            lastShared = n;
        }

        // Add decision diamond if branches diverge.
        if (branchLists.Count > 1)
        {
            var decision = new FlowGraphNode
            {
                Id = "__decision__",
                Label = "Condition /\nBranch?",
                Kind = FlowNodeKind.Decision,
                Column = col++,
                Row = 1,
                IsPlayable = false,
            };
            nodes.Add(decision);
            if (lastShared is not null)
            {
                edges.Add(new FlowGraphEdge
                {
                    FromId = lastShared.Id,
                    ToId = decision.Id,
                    IsHighlighted = lastShared.IsSelected,
                });
            }
            lastShared = decision;
        }

        // Lay out each branch on its own row after the shared prefix.
        int branchRow = 0;
        foreach (var (brLabel, items) in branchLists)
        {
            string shortLabel = brLabel.Contains('\u2014')
                ? brLabel[(brLabel.IndexOf('\u2014') + 1)..].Trim()
                : brLabel;
            var tail = items.Skip(prefixLen).ToList();
            if (tail.Count == 0) continue;

            FlowGraphNode? prev = lastShared;
            int bCol = col;
            for (int ti = 0; ti < tail.Count; ti++)
            {
                string tok = tail[ti];
                bool isEnd = ti == tail.Count - 1 &&
                             (tok.Contains("END", StringComparison.OrdinalIgnoreCase) ||
                              tok.Contains("OUTRO", StringComparison.OrdinalIgnoreCase) ||
                              tok.Contains("STOP", StringComparison.OrdinalIgnoreCase) ||
                              tok.Contains("FAIL", StringComparison.OrdinalIgnoreCase));
                var kind = (prefixLen == 0 && ti == 0 && branchLists.Count == 1)
                    ? FlowNodeKind.Start
                    : isEnd ? FlowNodeKind.End : FlowNodeKind.Section;
                var n = AddSectionNode(tok, bCol++, branchRow, kind);
                if (prev is not null)
                {
                    string edgeLbl = (prev.Kind == FlowNodeKind.Decision || (ti == 0 && branchLists.Count > 1))
                        ? shortLabel
                        : string.Empty;
                    bool exists = edges.Any(e => e.FromId == prev.Id && e.ToId == n.Id);
                    if (!exists)
                    {
                        edges.Add(new FlowGraphEdge
                        {
                            FromId = prev.Id,
                            ToId = n.Id,
                            Label = edgeLbl,
                            IsDashed = shortLabel.Contains("Alt", StringComparison.OrdinalIgnoreCase) ||
                                       shortLabel.Contains("Restart", StringComparison.OrdinalIgnoreCase),
                            IsHighlighted = n.IsSelected && (prev.Kind == FlowNodeKind.Decision || prev.IsSelected),
                        });
                    }
                }
                prev = n;
            }
            branchRow++;
        }

        // Also show script cancel/stop events as a dashed reference pill when present.
        if (mission.CancelCount > 0 && lastShared is not null)
        {
            var cancelNode = new FlowGraphNode
            {
                Id = "__cancel__",
                Label = "CANCEL / STOP",
                SubLabel = $"{mission.CancelCount} call(s)",
                Kind = FlowNodeKind.End,
                Column = col,
                Row = Math.Max(1, branchRow),
                IsPlayable = false,
            };
            nodes.Add(cancelNode);
            edges.Add(new FlowGraphEdge
            {
                FromId = lastShared.Id,
                ToId = cancelNode.Id,
                Label = "Cancel",
                IsDashed = true,
            });
        }

        MissionFlowGraph = new FlowGraphData { Nodes = nodes, Edges = edges };
    }

    private void SyncFlowGraphHighlights()
    {
        var graph = MissionFlowGraph;
        if (graph is null) return;
        var activeSet = BranchSequenceItems
            .Select(r => r.Token)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var n in graph.Nodes)
        {
            if (n.IsPlayable) n.IsSelected = activeSet.Contains(n.Token);
        }
        var byId = graph.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        // Highlight only edges actually traversed by the current sequence order.
        var seqTokens = BranchSequenceItems
            .Select(r => r.Token)
            .Where(t => t != MissionMixEngine.SilenceToken)
            .ToList();
        var activePairs = new HashSet<(string From, string To)>();
        for (int i = 0; i + 1 < seqTokens.Count; i++)
        {
            activePairs.Add((seqTokens[i].ToUpperInvariant(), seqTokens[i + 1].ToUpperInvariant()));
        }

        var updatedEdges = graph.Edges.Select(e =>
        {
            bool isSeqEdge = activePairs.Contains((e.FromId.ToUpperInvariant(), e.ToId.ToUpperInvariant()));
            bool isDecisionOut = byId.TryGetValue(e.FromId, out var fn) && fn.Kind == FlowNodeKind.Decision
                                 && byId.TryGetValue(e.ToId, out var tn) && tn.IsSelected;
            bool isDecisionIn = byId.TryGetValue(e.ToId, out var tn2) && tn2.Kind == FlowNodeKind.Decision
                                && byId.TryGetValue(e.FromId, out var fn2) && fn2.IsSelected;
            return new FlowGraphEdge
            {
                FromId = e.FromId,
                ToId = e.ToId,
                Label = e.Label,
                IsDashed = e.IsDashed,
                IsHighlighted = isSeqEdge || isDecisionOut || isDecisionIn,
            };
        }).ToList();
        graph.Edges.Clear();
        graph.Edges.AddRange(updatedEdges);
        FlowGraphHighlightVersion++;
    }

    public void ToggleFlowGraphToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        int existingIdx = -1;
        for (int i = 0; i < BranchSequenceItems.Count; i++)
        {
            if (string.Equals(BranchSequenceItems[i].Token, token, StringComparison.OrdinalIgnoreCase))
            {
                existingIdx = i;
                break;
            }
        }
        if (existingIdx >= 0)
        {
            BranchSequenceItems.RemoveAt(existingIdx);
        }
        else
        {
            // Exclusive path rule: deselect non-shared nodes belonging to a different branch row.
            var graph = MissionFlowGraph;
            var clicked = graph?.Nodes.FirstOrDefault(n =>
                n.IsPlayable && string.Equals(n.Token, token, StringComparison.OrdinalIgnoreCase));
            if (graph is not null && clicked is not null && !clicked.IsShared)
            {
                var conflicting = graph.Nodes
                    .Where(n => n.IsPlayable && !n.IsShared && n.Row != clicked.Row)
                    .Select(n => n.Token)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                for (int i = BranchSequenceItems.Count - 1; i >= 0; i--)
                {
                    if (conflicting.Contains(BranchSequenceItems[i].Token))
                        BranchSequenceItems.RemoveAt(i);
                }
            }

            var piece = _scoreCache.Pieces.FirstOrDefault(p =>
                string.Equals(p.Name, token, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Id, token, StringComparison.OrdinalIgnoreCase));
            BranchSequenceItems.Add(new BranchSequenceRow(
                token,
                BranchSequenceItems.Count + 1,
                piece?.DurationSeconds ?? 0,
                piece?.Bpm ?? 0));
        }

        // Reorder by graph column (when available) and renumber rows cleanly (01., 02., ...).
        var colMap = MissionFlowGraph?.Nodes
            .Where(n => n.IsPlayable && !string.IsNullOrWhiteSpace(n.Token))
            .GroupBy(n => n.Token, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Column, StringComparer.OrdinalIgnoreCase);
        var sortedTokens = BranchSequenceItems
            .Select((r, idx) => (r.Token, SortKey: colMap is not null && colMap.TryGetValue(r.Token, out int c) ? c : int.MaxValue / 2 + idx))
            .OrderBy(x => x.SortKey)
            .Select(x => x.Token)
            .ToList();
        BranchSequenceItems.Clear();
        var pieceByName = _scoreCache.Pieces
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < sortedTokens.Count; i++)
        {
            string tok = sortedTokens[i];
            pieceByName.TryGetValue(tok, out var p);
            BranchSequenceItems.Add(new BranchSequenceRow(tok, i + 1, p?.DurationSeconds ?? 0, p?.Bpm ?? 0));
        }

        SyncMissionFlowCheckboxes();
        SyncFlowGraphHighlights();
        RecalculateBranchDuration();
    }

    public async Task PlayFlowGraphTokenAsync(string token)
    {
        var piece = _scoreCache.Pieces.FirstOrDefault(p =>
            string.Equals(p.Name, token, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Id, token, StringComparison.OrdinalIgnoreCase));
        if (piece is null) return;
        SelectedScorePiece = piece;
        await PlaySelectedScorePieceAsync();
    }
    public IReadOnlyList<string> BranchTransitionOptions { get; } =
    [
        "Auto (Beat / 1.5 s)",
        "1.5 s Crossfade",
        "2 s Pause",
        "0 s Hard Cut",
    ];
    [ObservableProperty] private string _selectedBranchTransitionOption = "Auto (Beat / 1.5 s)";
    private bool _syncingMissionFlow;

    partial void OnSelectedBranchTransitionOptionChanged(string value) => RecalculateBranchDuration();

    private BranchTransitionMode ParseSelectedTransitionMode() => SelectedBranchTransitionOption switch
    {
        "1.5 s Crossfade" => BranchTransitionMode.Crossfade1500ms,
        "2 s Pause" => BranchTransitionMode.Pause2s,
        "0 s Hard Cut" => BranchTransitionMode.HardCut,
        _ => BranchTransitionMode.Auto,
    };

    private static string ClassifyMissionPhase(ScorePiece piece)
    {
        string text = $"{piece.Title} {piece.Name}".ToUpperInvariant();
        if (text.Contains("INTRO") || text.Contains("OPEN") || text.Contains("START") || text.Contains("ARRIV"))
            return "Intro / Start";
        if (text.Contains("STEALTH") || text.Contains("SNEAK") || text.Contains("IDLE") || text.Contains("HID") || text.Contains("AMBIENT"))
            return "Stealth / Idle";
        if (text.Contains("TENS") || text.Contains("SUSP") || text.Contains("BUILD") || text.Contains("APPROACH") || text.Contains("WAIT"))
            return "Tension / Build";
        if (text.Contains("ACTION") || text.Contains("COMBAT") || text.Contains("CHASE") || text.Contains("ESCAPE") || text.Contains("FIGHT") || text.Contains("HEIST") || text.Contains("SHOOT"))
            return "Action / Chase";
        if (text.Contains("OUTRO") || text.Contains("END") || text.Contains("FINISH") || text.Contains("RESOLV") || text.Contains("COMPLETE"))
            return "Outro / End";
        return "Sections / Other";
    }

    private static int PhaseSortOrder(string phase) => phase switch
    {
        "Intro / Start" => 0,
        "Stealth / Idle" => 1,
        "Tension / Build" => 2,
        "Action / Chase" => 3,
        "Sections / Other" => 4,
        "Outro / End" => 5,
        _ => 6,
    };

    private void RebuildMissionFlowTree(MissionScriptEntry? mission)
    {
        MissionFlowPhases.Clear();
        if (mission is null) return;

        string subgroup = mission.ScoreSubgroup;
        var pieces = new List<ScorePiece>();
        if (!string.IsNullOrWhiteSpace(subgroup))
        {
            pieces.AddRange(_scoreCache.Pieces.Where(p =>
                string.Equals(p.Subgroup, subgroup, StringComparison.OrdinalIgnoreCase)));
        }

        if (pieces.Count == 0 && mission.MatchedEvents.Count > 0)
        {
            var matchedSubgroups = mission.MatchedEvents
                .Select(e => e.Subgroup)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            pieces.AddRange(_scoreCache.Pieces.Where(p => matchedSubgroups.Contains(p.Subgroup)));
        }

        if (pieces.Count == 0) return;

        var activeSet = BranchSequenceItems
            .Select(r => r.Token)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _syncingMissionFlow = true;
        try
        {
            foreach (var grp in pieces
                         .GroupBy(ClassifyMissionPhase)
                         .OrderBy(g => PhaseSortOrder(g.Key)))
            {
                var phaseNode = new MissionFlowPhaseNode(grp.Key);
                foreach (var p in grp.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
                {
                    string token = !string.IsNullOrWhiteSpace(p.Name) ? p.Name : p.Id;
                    bool isChecked = activeSet.Contains(token) || activeSet.Contains(p.Id);
                    phaseNode.Items.Add(new MissionFlowItemNode(
                        token,
                        p.Title,
                        p.DurationSeconds,
                        p.Bpm,
                        isChecked,
                        OnMissionFlowItemToggled));
                }
                MissionFlowPhases.Add(phaseNode);
            }
        }
        finally
        {
            _syncingMissionFlow = false;
        }
    }

    private void SyncMissionFlowCheckboxes()
    {
        if (_syncingMissionFlow) return;
        var activeSet = BranchSequenceItems
            .Select(r => r.Token)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _syncingMissionFlow = true;
        try
        {
            foreach (var phase in MissionFlowPhases)
            {
                foreach (var item in phase.Items)
                    item.IsChecked = activeSet.Contains(item.Token);
            }
        }
        finally
        {
            _syncingMissionFlow = false;
        }
    }

    private void OnMissionFlowItemToggled(MissionFlowItemNode item, bool isChecked)
    {
        if (_syncingMissionFlow) return;
        if (isChecked)
        {
            if (BranchSequenceItems.All(r => !string.Equals(r.Token, item.Token, StringComparison.OrdinalIgnoreCase)))
            {
                BranchSequenceItems.Add(new BranchSequenceRow(
                    item.Token,
                    BranchSequenceItems.Count + 1,
                    item.DurationSeconds,
                    item.Bpm));
            }
        }
        else
        {
            for (int i = BranchSequenceItems.Count - 1; i >= 0; i--)
            {
                if (string.Equals(BranchSequenceItems[i].Token, item.Token, StringComparison.OrdinalIgnoreCase))
                    BranchSequenceItems.RemoveAt(i);
            }
        }
        SyncFlowGraphHighlights();
        RecalculateBranchDuration();
    }
    public ObservableCollection<RpfEntry> RpfEntries { get; } = [];
    public ObservableCollection<string> RpfTypeOptions { get; } = ["All types"];
    public ObservableCollection<StemToggleItem> ActiveStems { get; } = [];
    public ObservableCollection<ToolDebugRow> DebugPipelineRows { get; } = [];
    public ObservableCollection<DeviceSupportedFormatInfo> DebugSupportedFormats { get; } = [];
    public ObservableCollection<string> AudioDevices { get; } = [];

    public IReadOnlyList<string> ExportFormats { get; } = ["Opus (lossless)", "WAV 32-bit float (native)", "FLAC 24-bit (ffmpeg)", "MP3 320k (ffmpeg)", "Audacity (.lof + stems)"];
    public IReadOnlyList<string> Languages { get; } = ["en", "de"];
    public bool HasActiveStems => ActiveStems.Count > 0;
    public bool HasNowPlaying => !string.IsNullOrWhiteSpace(NowPlayingText);

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private string _selectedLanguage = "en";
    [ObservableProperty] private string _outputFolder = string.Empty;
    [ObservableProperty] private string _selectedExportFormat = "Opus (lossless)";
    [ObservableProperty] private bool _groupByStation = true;
    [ObservableProperty] private bool _groupByContainer;
    [ObservableProperty] private bool _useScanCache = true;
    [ObservableProperty] private bool _splitMixesAtMarkers;
    [ObservableProperty] private bool _writeM3u8 = true;
    [ObservableProperty] private double _minDurationSeconds;
    [ObservableProperty] private string _streamSearch = string.Empty;
    [ObservableProperty] private StreamRowItem? _selectedStream;
    [ObservableProperty] private object? _selectedStreamNode;

    // Score & Branches
    [ObservableProperty] private string _scoreArchivePath = string.Empty;
    [ObservableProperty] private string _scoreSearch = string.Empty;
    [ObservableProperty] private double _scoreMinSeconds = 30.0;
    [ObservableProperty] private bool _scoreStemsOnly;
    [ObservableProperty] private bool _scoreFlatHeadroom;
    [ObservableProperty] private ScoreGroupNode? _selectedScoreCategory;
    [ObservableProperty] private ScorePiece? _selectedScorePiece;
    [ObservableProperty] private ScoreStemInfo? _selectedScoreStem;

    /// <summary>The catalog's sections and events: the live player's pads and the story's targets.</summary>
    public MusicModel ScoreMusic => _scoreCache.Music;
    [ObservableProperty] private string _scoreDetailsHeader = "Select a score piece to inspect its streams / stems.";
    [ObservableProperty] private string _scoreCountText = string.Empty;
    [ObservableProperty] private string _streamSummaryText = string.Empty;
    [ObservableProperty] private object? _selectedScoreNode;
    [ObservableProperty] private BranchPreset? _selectedBranch;

    // Mission Mixes & Branch Builder
    [ObservableProperty] private string _scriptsFolder = string.Empty;
    [ObservableProperty] private string _extraNamesPath = string.Empty;
    [ObservableProperty] private string _missionSearch = string.Empty;
    [ObservableProperty] private bool _onlyMatchedMissions = true;
    [ObservableProperty] private MissionScriptEntry? _selectedMission;
    [ObservableProperty] private int _selectedSequenceIndex = -1;
    [ObservableProperty] private string _branchTotalDuration = "0:00";

    // RPF9 Archive Contents
    [ObservableProperty] private string _rpfArchivePath = string.Empty;
    [ObservableProperty] private string _selectedRpfType = "All types";
    [ObservableProperty] private string _rpfSummaryText = string.Empty;
    [ObservableProperty] private RpfEntry? _selectedRpfEntry;
    public bool HasMissionScan => _missionCache is { Missions.Count: > 0 };

    // Playback & Status
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string _statusText = "Ready.";
    [ObservableProperty] private string _nowPlayingText = string.Empty;
    [ObservableProperty] private string _timeDisplay = "0:00 / 0:00";
    [ObservableProperty] private double _seekPosition;
    [ObservableProperty] private double _seekMaximum = 1.0;
    [ObservableProperty] private double _volume = 0.8;

    // SoundFlow playback features (speed, balance, EQ, night mode, A-B loop, spectrum)
    [ObservableProperty] private double _playbackSpeed = 1.0;
    [ObservableProperty] private double _pan = 0.5;
    [ObservableProperty] private bool _eqEnabled;
    [ObservableProperty] private string _eqSummaryText = "EQ off";
    [ObservableProperty] private bool _nightModeCompressor;
    [ObservableProperty] private string _loopLabel = string.Empty;
    [ObservableProperty] private string _spectrumText = string.Empty;
    private readonly double[] _eqGains = new double[NativeAudioHost.EqFrequencies.Length];
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _verboseLogging = true;
    [ObservableProperty] private string _logText = string.Empty;
    [ObservableProperty] private double _debugPeakLeft;
    [ObservableProperty] private double _debugPeakRight;
    [ObservableProperty] private string _debugMeterLeftText = "-96.0 dBFS";
    [ObservableProperty] private string _debugMeterRightText = "-96.0 dBFS";
    [ObservableProperty] private string _debugDeviceHeader = string.Empty;
    [ObservableProperty] private string _selectedAudioDevice = string.Empty;
    [ObservableProperty] private bool _exportChapters;
    [ObservableProperty] private bool _exportCoverArt;
    [ObservableProperty] private bool _exportLoopChunks;
    [ObservableProperty] private bool _exportReplayGain;
    [ObservableProperty] private bool _exportJsonSidecar;
    [ObservableProperty] private bool _applyHeadroom = true;
    [ObservableProperty] private string _selectedCodecFilter = "Music";
    [ObservableProperty] private StreamInfoRow? _selectedStreamInfo;
    [ObservableProperty] private bool _isInfoDrawerOpen;
    [ObservableProperty] private double[] _waveformPeaks = [];
    [ObservableProperty] private double[] _markerSeconds = [];
    [ObservableProperty] private double[] _markerKinds = [];
    [ObservableProperty] private double _loopRegionStart;
    [ObservableProperty] private double _loopRegionEnd;
    [ObservableProperty] private bool _hasLoopRegion;
    private int _timeDisplayMode;
    private string _activePlayingKey = string.Empty;
    private SequentialBranchDataProvider? _activeBranchProvider;
    private List<int> _activeBranchRowIndices = [];
    private string _activeBranchLabel = string.Empty;
    private string _activeBranchContextName = string.Empty;
    public bool IsDraggingSeek { get; set; }
    public string PlayButtonText => IsPlaying ? Loc["btn_pause"] : Loc["btn_play"];
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayButtonText));
    partial void OnNowPlayingTextChanged(string value) => OnPropertyChanged(nameof(HasNowPlaying));
    partial void OnSeekPositionChanged(double value)
    {
        if (IsDraggingSeek)
        {
            UpdateTimeDisplay(value, SeekMaximum);
        }
    }
    partial void OnSplitMixesAtMarkersChanged(bool value) { _settings.SplitMixesAtMarkers = value; SaveSettings(); }
    partial void OnWriteM3u8Changed(bool value) { _settings.WriteM3u8 = value; SaveSettings(); }
    partial void OnExportChaptersChanged(bool value) { _settings.ExportChapters = value; SaveSettings(); }
    partial void OnExportCoverArtChanged(bool value) { _settings.ExportCoverArt = value; SaveSettings(); }
    partial void OnExportLoopChunksChanged(bool value) { _settings.ExportLoopChunks = value; SaveSettings(); }
    partial void OnExportReplayGainChanged(bool value) { _settings.ExportReplayGain = value; SaveSettings(); }
    partial void OnExportJsonSidecarChanged(bool value) { _settings.ExportJsonSidecar = value; SaveSettings(); }
    partial void OnApplyHeadroomChanged(bool value) { _settings.ApplyHeadroom = value; SaveSettings(); }
    partial void OnSelectedCodecFilterChanged(string value) => RefreshFilteredStreams();

    /// <summary>Opens or closes the stream-info drawer on the right of the stream list.</summary>
    [RelayCommand]
    private void ToggleInfoDrawer() => IsInfoDrawerOpen = !IsInfoDrawerOpen;

    /// <summary>Codec filter entries for the stream list (plan section 6).</summary>
    public IReadOnlyList<string> CodecFilterOptions { get; } = ["Music", "All", "Opus", "PCM16", "Float32", "XMA2", "Banks"];
    public bool CanToggleScoreStems => ParseSelectedFormat() != ExportFormat.AudacityLof;
    partial void OnSelectedExportFormatChanged(string value)
    {
        _settings.SelectedExportFormat = value;
        SaveSettings();
        OnPropertyChanged(nameof(CanToggleScoreStems));
    }
    partial void OnScoreArchivePathChanged(string value) { _settings.ScoreArchivePath = value; SaveSettings(); }
    partial void OnSelectedRpfTypeChanged(string value) => RefreshFilteredRpfEntries();
    partial void OnMissionSearchChanged(string value) => RefreshMissionList();

    public bool HasFfmpeg => FfmpegLocator.FindFfmpeg() is not null;
    public string FfmpegStatusText => FfmpegLocator.FindFfmpeg() is { } p
        ? $"FFmpeg detected: {p}"
        : "FFmpeg not found (native Opus/WAV playback & export work without FFmpeg).";
    public string AppVersionLabel
    {
        get
        {
            var v = typeof(ToolMainViewModel).Assembly.GetName().Version;
            return v is not null ? $"Version {v.Major}.{v.Minor}.{v.Build}" : "Version 1.0.0";
        }
    }
    public string RuntimeInfoLabel =>
        $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}  •  {System.Runtime.InteropServices.RuntimeInformation.OSDescription}";

    public ToolMainViewModel(AppPaths? paths = null)
    {
        _paths = paths ?? AppPaths.Default;
        _paths.EnsureDirectories();
        LegacyDataMigrator.RunIfNeeded(_paths);

        _settings = NextJson.LoadOrDefault(_paths.ToolSettingsFile, () => new ToolSettingsDto());
        _nameStore = new NameStore(_paths.TrackNamesFile);
        OpenViStrings.Load(_paths);

        _selectedLanguage = _settings.Language;
        I18n.CurrentLanguage = _settings.Language;
        ThemeService.Apply(_settings.Theme);

        _outputFolder = string.IsNullOrWhiteSpace(_settings.LastOutputDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "AWC-Export")
            : _settings.LastOutputDir;
        _scoreArchivePath = !string.IsNullOrWhiteSpace(_settings.ScoreArchivePath) ? _settings.ScoreArchivePath : _settings.LastArchivePath;
        _scoreMinSeconds = _settings.ScoreMinSeconds;
        _scoreFlatHeadroom = _settings.ScoreFlatHeadroom;
        _rpfArchivePath = _settings.LastArchivePath;
        _scriptsFolder = _settings.LastScriptsDir;
        _extraNamesPath = _settings.LastNamesPath;
        _groupByStation = _settings.GroupByStation;
        _useScanCache = _settings.UseScanCache;
        _splitMixesAtMarkers = _settings.SplitMixesAtMarkers;
        _writeM3u8 = _settings.WriteM3u8;
        _exportChapters = _settings.ExportChapters;
        _exportCoverArt = _settings.ExportCoverArt;
        _exportLoopChunks = _settings.ExportLoopChunks;
        _exportReplayGain = _settings.ExportReplayGain;
        _exportJsonSidecar = _settings.ExportJsonSidecar;
        _applyHeadroom = _settings.ApplyHeadroom;
        if (!string.IsNullOrWhiteSpace(_settings.SelectedExportFormat) && ExportFormats.Contains(_settings.SelectedExportFormat))
        {
            _selectedExportFormat = _settings.SelectedExportFormat;
        }
        _verboseLogging = _settings.VerboseLogging;
        _minDurationSeconds = _settings.MinDurationSeconds;
        _volume = _settings.Volume;
        _playbackSpeed = _settings.PlaybackSpeed;
        _pan = _settings.Pan;
        for (int i = 0; i < NativeAudioHost.EqFrequencies.Length; i++)
        {
            double g = i < _settings.EqGains.Count ? _settings.EqGains[i] : 0.0;
            _eqGains[i] = g;
            _audioHost.SetEqBand(i, (float)g);
        }

        _eqEnabled = _settings.EqEnabled;
        _audioHost.EqEnabled = _eqEnabled;
        _nightModeCompressor = _settings.NightModeCompressor;
        _audioHost.NightModeCompressor = _nightModeCompressor;
        UpdateEqSummary();
        I18n.LanguageChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(PlayButtonText));
            RefreshFilteredScore();
        });
        _audioHost.Volume = (float)_volume;
        AudioDevices.Add("System Default");
        foreach (string dev in _audioHost.GetPlaybackDeviceNames())
        {
            AudioDevices.Add(dev);
        }
        _selectedAudioDevice = !string.IsNullOrWhiteSpace(_settings.AudioDeviceName) && AudioDevices.Contains(_settings.AudioDeviceName)
            ? _settings.AudioDeviceName
            : "System Default";
        if (_selectedAudioDevice != "System Default")
        {
            _audioHost.SetPreferredDevice(_selectedAudioDevice);
        }
        ActiveStems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasActiveStems));
        _audioHost.PlaybackEnded += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            ClearActiveBranchHighlight();
            IsPlaying = false;
            StatusText = I18n.Tr("st_ready");
        });

        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _playbackTimer.Tick += OnPlaybackTick;
        _playbackTimer.Start();

        LoadCachedScoreAndMissions();

        // Auto-load last scanned folder/files (falling back to migrated radio RPF folder or score archive folder)
        var initialPaths = ResolveInitialScanPaths();
        if (initialPaths.Count > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsBusy && _allStreams.Count == 0)
                {
                    _ = ScanPathsAsync(initialPaths);
                }
            });
        }
    }

    private List<string> ResolveInitialScanPaths()
    {
        var valid = _settings.LastScanPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && (Directory.Exists(p) || File.Exists(p)))
            .ToList();
        if (valid.Count > 0) return valid;

        string? seedArchive = !string.IsNullOrWhiteSpace(_settings.LastArchivePath) && File.Exists(_settings.LastArchivePath)
            ? _settings.LastArchivePath
            : !string.IsNullOrWhiteSpace(_scoreCache.ArchivePath) && File.Exists(_scoreCache.ArchivePath)
                ? _scoreCache.ArchivePath
                : NextJson.LoadOrDefault(_paths.RadioSettingsFile, () => new RadioSettingsDto()).RpfPath;

        if (!string.IsNullOrWhiteSpace(seedArchive) && File.Exists(seedArchive))
        {
            string? dir = Path.GetDirectoryName(seedArchive);
            return !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) ? [dir] : [seedArchive];
        }

        return [];
    }

    public void ApplyCommandLineArgs(string[] args)
    {
        foreach (string arg in args)
        {
            if (arg.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                SelectedLanguage = arg[7..];
            }
            else if (arg.Equals("--score", StringComparison.OrdinalIgnoreCase))
            {
                SelectedTabIndex = 1;
            }
            else if (File.Exists(arg) || Directory.Exists(arg))
            {
                _ = ScanPathsAsync([arg]);
            }
        }
    }

    partial void OnVerboseLoggingChanged(bool value)
    {
        CrashLogger.VerboseEnabled = value;
        _settings.VerboseLogging = value;
        SaveSettings();
    }

    partial void OnGroupByStationChanged(bool value)
    {
        _settings.GroupByStation = value;
        SaveSettings();
        foreach (var s in _allStreams)
        {
            s.GroupLabel = value && !string.IsNullOrEmpty(s.StationLabel) ? s.StationLabel : s.PositionLabel;
        }
        RefreshFilteredStreams();
    }

    partial void OnGroupByContainerChanged(bool value) => RefreshFilteredStreams();

    partial void OnSelectedLanguageChanged(string value)
    {
        I18n.CurrentLanguage = value;
        _settings.Language = value;
        SaveSettings();
    }

    partial void OnVolumeChanged(double value)
    {
        _audioHost.Volume = (float)Math.Clamp(value, 0.0, 1.0);
        _settings.Volume = value;
        SaveSettings();
    }

    partial void OnPlaybackSpeedChanged(double value)
    {
        _audioHost.PlaybackSpeed = (float)Math.Clamp(value, 0.25, 2.0);
        _settings.PlaybackSpeed = value;
        SaveSettings();
    }

    partial void OnPanChanged(double value)
    {
        _audioHost.Pan = (float)Math.Clamp(value, 0.0, 1.0);
        _settings.Pan = value;
        SaveSettings();
    }

    partial void OnEqEnabledChanged(bool value)
    {
        _audioHost.EqEnabled = value;
        _settings.EqEnabled = value;
        UpdateEqSummary();
        SaveSettings();
    }

    partial void OnNightModeCompressorChanged(bool value)
    {
        _audioHost.NightModeCompressor = value;
        _settings.NightModeCompressor = value;
        SaveSettings();
    }

    /// <summary>Sets one EQ band from the UI slider (index 0–9, gain −12…+12 dB).</summary>
    public void ApplyEqBand(int index, double gainDb)
    {
        _eqGains[Math.Clamp(index, 0, _eqGains.Length - 1)] = gainDb;
        _audioHost.SetEqBand(index, (float)gainDb);
        _settings.EqGains = _eqGains.ToList();
        UpdateEqSummary();
        SaveSettings();
    }

    public double GetEqBand(int index) => _eqGains[Math.Clamp(index, 0, _eqGains.Length - 1)];

    private void UpdateEqSummary()
    {
        EqSummaryText = !EqEnabled
            ? I18n.Tr("eq_disabled")
            : _eqGains.All(g => Math.Abs(g) < 0.05) ? I18n.Tr("eq_flat") : I18n.Tr("eq_on");
    }

    [RelayCommand]
    private void SetLoopA()
    {
        _loopA = _audioHost.PositionSeconds;
        ApplyLoopPoints();
    }

    [RelayCommand]
    private void SetLoopB()
    {
        _loopB = _audioHost.PositionSeconds;
        ApplyLoopPoints();
    }

    [RelayCommand]
    private void ClearLoop()
    {
        _loopA = null;
        _loopB = null;
        _audioHost.ClearLoopPoints();
        LoopLabel = string.Empty;
    }

    private double? _loopA;
    private double? _loopB;

    private void ApplyLoopPoints()
    {
        if (_loopA is not { } a) return;
        if (_loopB is not { } b)
        {
            _audioHost.SetLoopPoints(a, 0.0);
            LoopLabel = $"{I18n.Tr("loop_from")} {TimeSpan.FromSeconds(a):mm\\:ss}";
            return;
        }

        double start = Math.Min(a, b), end = Math.Max(a, b);
        _audioHost.SetLoopPoints(start, end);
        LoopLabel = $"{I18n.Tr("loop_ab")} {TimeSpan.FromSeconds(start):mm\\:ss}–{TimeSpan.FromSeconds(end):mm\\:ss}";
    }

    partial void OnStreamSearchChanged(string value) => RefreshFilteredStreams();
    partial void OnMinDurationSecondsChanged(double value)
    {
        _settings.MinDurationSeconds = value;
        SaveSettings();
        RefreshFilteredStreams();
    }
    partial void OnScoreSearchChanged(string value) => RefreshFilteredScore();
    partial void OnScoreMinSecondsChanged(double value) => RefreshFilteredScore();
    partial void OnScoreFlatHeadroomChanged(bool value)
    {
        _settings.ScoreFlatHeadroom = value;
        SaveSettings();
    }
    partial void OnOnlyMatchedMissionsChanged(bool value) => RefreshMissionList();
    partial void OnUseScanCacheChanged(bool value)
    {
        _settings.UseScanCache = value;
        SaveSettings();
    }
    partial void OnOutputFolderChanged(string value)
    {
        _settings.LastOutputDir = value;
        SaveSettings();
    }
    partial void OnSelectedAudioDeviceChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            string? dev = value == "System Default" ? null : value;
            _audioHost.SetPreferredDevice(dev);
            _settings.AudioDeviceName = dev ?? string.Empty;
            SaveSettings();
            CrashLogger.LogInfo($"Switched audio output device to: {value}");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("SetPreferredDevice", ex);
            StatusText = $"Audio device error: {ex.Message}";
        }
    }
    partial void OnSelectedStreamNodeChanged(object? value) => SelectedStream = value as StreamRowItem;
    partial void OnSelectedStreamChanged(StreamRowItem? value)
    {
        if (value is not null)
        {
            IsInfoDrawerOpen = true;
        }

        _ = LoadStreamInfoAsync(value);
    }
    partial void OnSelectedScoreNodeChanged(object? value)
    {
        if (value is ScorePieceTreeRow row)
        {
            SelectedScorePiece = row.Piece;
        }
        else if (value is ScoreGroupNode grp)
        {
            SelectedScorePiece = null;
            if (!grp.IsTopGroup && !string.IsNullOrWhiteSpace(grp.SubgroupKey))
            {
                PopulateBranchesForSubgroup(grp.SubgroupKey);
            }
            else if (grp.IsTopGroup)
            {
                var groupPieces = grp.Children
                    .OfType<ScoreGroupNode>()
                    .SelectMany(sg => sg.Children.OfType<ScorePieceTreeRow>())
                    .Select(r => r.Piece)
                    .ToList();
                PopulateBranchesForPieces(grp.Name, groupPieces);
            }
        }
        else
        {
            SelectedScorePiece = null;
        }
    }

    [RelayCommand]
    private void ExpandAllStreams()
    {
        foreach (var g in StreamTreeNodes) g.IsExpanded = true;
    }

    [RelayCommand]
    private void CollapseAllStreams()
    {
        foreach (var g in StreamTreeNodes) g.IsExpanded = false;
    }

    [RelayCommand]
    private void ExpandAllScore()
    {
        var targets = SelectedScoreCategory is not null ? [SelectedScoreCategory] : ScoreTreeNodes.ToArray();
        foreach (var g in targets)
        {
            g.IsExpanded = true;
            foreach (var c in g.Children.OfType<ScoreGroupNode>()) c.IsExpanded = true;
        }
    }

    [RelayCommand]
    private void CollapseAllScore()
    {
        var targets = SelectedScoreCategory is not null ? [SelectedScoreCategory] : ScoreTreeNodes.ToArray();
        foreach (var g in targets)
        {
            foreach (var c in g.Children.OfType<ScoreGroupNode>()) c.IsExpanded = false;
        }
    }

    partial void OnSelectedScorePieceChanged(ScorePiece? value)
    {
        ActiveBranches.Clear();
        SelectedPieceStems.Clear();
        SelectedScoreStem = null;
        if (value is null)
        {
            ScoreDetailsHeader = "Select a score piece to inspect its streams / stems.";
            return;
        }

        var uniqueStems = value.Stems
            .Where(s => s.BaseOffset > 0)
            .GroupBy(s => (s.BaseOffset, s.StreamIndex))
            .Select(g => g.First())
            .ToList();
        foreach (var st in uniqueStems)
        {
            SelectedPieceStems.Add(st);
        }
        SelectedScoreStem = SelectedPieceStems.FirstOrDefault();
        ScoreDetailsHeader = $"{value.Title}  ({value.Name})  —  {SelectedPieceStems.Count} stem(s)";

        string subKey = string.IsNullOrWhiteSpace(value.Subgroup) ? "(General)" : value.Subgroup;
        PopulateBranchesForSubgroup(subKey);
    }

    private void PopulateBranchesForSubgroup(string subgroup)
    {
        ActiveBranches.Clear();
        _activeBranchContextName = subgroup;
        bool isGeneral = subgroup.Equals("(General)", StringComparison.OrdinalIgnoreCase);
        var subPieces = _scoreCache.Pieces
            .Where(p => isGeneral
                ? string.IsNullOrWhiteSpace(p.Subgroup)
                : p.Subgroup.Equals(subgroup, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (subPieces.Count == 0) return;
        foreach (var br in MissionMixEngine.BranchesForSubgroup(subgroup, subPieces, _missionCache))
        {
            ActiveBranches.Add(br);
        }
        SelectedBranch = ActiveBranches.FirstOrDefault();
    }

    private void PopulateBranchesForPieces(string groupLabel, IReadOnlyList<ScorePiece> pieces)
    {
        ActiveBranches.Clear();
        _activeBranchContextName = groupLabel;
        if (pieces.Count == 0) return;
        foreach (var br in MissionMixEngine.SuggestBranches(pieces))
        {
            ActiveBranches.Add(br);
        }
        SelectedBranch = ActiveBranches.FirstOrDefault();
    }

    partial void OnSelectedMissionChanged(MissionScriptEntry? value)
    {
        SelectedMissionCalls.Clear();
        ScriptCallsHeader = "Script Calls (0)";
        ActiveBranches.Clear();
        BranchSequenceItems.Clear();
        _activeBranchContextName = string.Empty;
        if (value is null) return;
        _activeBranchContextName = !string.IsNullOrWhiteSpace(value.ScoreSubgroup)
            ? value.ScoreSubgroup
            : value.Name;

        var matchedByHash = value.MatchedEvents.ToDictionary(e => e.Hash);
        foreach (var call in value.OrderedCalls)
        {
            string name = matchedByHash.TryGetValue(call.Hash, out var ev) ? ev.EventName : "(unmatched)";
            SelectedMissionCalls.Add(new ScriptCallRow
            {
                Action = call.Action.ToString(),
                Offset = call.Offset,
                HashHex = $"0x{call.Hash:X8}",
                EventName = name,
            });
        }
        ScriptCallsHeader = value.PrepareCount > 0 || value.CancelCount > 0
            ? $"Script Calls ({SelectedMissionCalls.Count} · P:{value.PrepareCount} C:{value.CancelCount})"
            : $"Script Calls ({SelectedMissionCalls.Count})";
        foreach (var br in value.Branches)
        {
            ActiveBranches.Add(br);
        }
        SelectedBranch = ActiveBranches.FirstOrDefault();
        RebuildMissionFlowTree(value);
        RebuildFlowGraph(value);
    }

    partial void OnSelectedBranchChanged(BranchPreset? value)
    {
        BranchSequenceItems.Clear();
        if (value is null)
        {
            SyncMissionFlowCheckboxes();
            SyncFlowGraphHighlights();
            BranchTotalDuration = "0:00";
            return;
        }

        var byName = _scoreCache.Pieces
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        int idx = 0;
        foreach (string item in value.Items)
        {
            idx++;
            byName.TryGetValue(item, out var piece);
            BranchSequenceItems.Add(new BranchSequenceRow(item, idx, piece?.DurationSeconds ?? 0, piece?.Bpm ?? 0));
        }
        SyncMissionFlowCheckboxes();
        SyncFlowGraphHighlights();
        RecalculateBranchDuration();
    }

    public async Task ScanPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || IsBusy) return;
        _settings.LastScanPaths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        SaveSettings();
        BeginWork("Scanning archives…");
        var ct = _workCts!.Token;

        try
        {
            var targets = new List<string>();
            foreach (string p in paths)
            {
                if (Directory.Exists(p))
                {
                    targets.AddRange(Directory.EnumerateFiles(p, "*.*", SearchOption.AllDirectories)
                        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".rpf" or ".awc"));
                }
                else if (File.Exists(p))
                {
                    targets.Add(p);
                }
            }

            _allStreams.Clear();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int fileIdx = 0;
            foreach (string target in targets)
            {
                ct.ThrowIfCancellationRequested();
                fileIdx++;
                string fileName = Path.GetFileName(target);
                CrashLogger.LogInfo($"Scanning ({fileIdx}/{targets.Count}): {target} (useCache={UseScanCache})");
                Dispatcher.UIThread.Post(() =>
                    StatusText = $"Scanning {fileName} ({fileIdx}/{targets.Count})…");

                if (target.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                {
                    bool isAudioRpf = fileName.Equals("audio.rpf", StringComparison.OrdinalIgnoreCase);
                    if (isAudioRpf)
                    {
                        ScoreArchivePath = target;
                    }
                    if (isAudioRpf || string.IsNullOrWhiteSpace(RpfArchivePath))
                    {
                        RpfArchivePath = target;
                    }
                    if (isAudioRpf || string.IsNullOrWhiteSpace(_settings.LastArchivePath))
                    {
                        _settings.LastArchivePath = target;
                        SaveSettings();
                    }
                }

                bool useCache = UseScanCache;
                var scanResult = await Task.Run(() =>
                    AwcScanner.ScanContainerCached(
                        target,
                        (p, found, total) => Dispatcher.UIThread.Post(() =>
                        {
                            ProgressValue = p;
                            StatusText = $"Scanning {fileName} ({fileIdx}/{targets.Count}) — {p:P1} • {found:N0} music AWCs / {total:N0} headers • {StreamRowItem.FormatClock(sw.Elapsed.TotalSeconds)}";
                        }),
                        ct,
                        useCache), ct);

                CrashLogger.LogInfo($"Finished {fileName}: {scanResult.Items.Count} music AWCs ({scanResult.TotalAwc} total headers), fromCache={scanResult.FromCache}, elapsed={sw.Elapsed.TotalSeconds:F1}s");
                AwcScanner.AddGroups(scanResult.Items);

                // The station view is driven by radio-index.json; the Radio app built it, the Tool only read it.
                // Build it once from audio.rpf when it is missing (it reuses the scan cache just written).
                bool isAudioArchive = fileName.Equals("audio.rpf", StringComparison.OrdinalIgnoreCase);
                var existingRadio = isAudioArchive ? RadioIndexLoader.Load(_paths) : null;
                if (isAudioArchive && (existingRadio!.Stations.Count == 0 || !existingRadio.Stations.Any(s => s.IsClubOrMix)))
                {
                    Dispatcher.UIThread.Post(() => StatusText = $"Building the station index from {fileName}…");
                    var stationIndex = await Task.Run(() => RadioIndexBuilder.LoadOrBuild(
                        target,
                        null,
                        _paths,
                        (frac, msg) => Dispatcher.UIThread.Post(() =>
                        {
                            ProgressValue = frac;
                            StatusText = msg;
                        }),
                        ct,
                        forceRebuild: true), ct);
                    CrashLogger.LogInfo($"Station index: {stationIndex.Stations.Count} station(s), {stationIndex.Stations.Sum(s => s.Songs.Count)} song(s).");
                }

                // Build station / track / podcast lookup from migrated radio-index.json + group_names + advert_names
                var radioIdx = RadioIndexLoader.Load(_paths);
                var byTrackKey = new Dictionary<string, (string Station, string Title, string Artist, string Subfolder)>(StringComparer.Ordinal);
                static void IndexStationPool(
                    Dictionary<string, (string Station, string Title, string Artist, string Subfolder)> map,
                    string stationName,
                    IEnumerable<RadioTrackEntry> tracks,
                    string subfolder)
                {
                    foreach (var tr in tracks)
                    {
                        map.TryAdd(tr.Key, (stationName, tr.Title, tr.Artist, subfolder));
                        foreach (var pt in tr.Parts)
                        {
                            map.TryAdd($"{pt.BaseOffset}_{pt.StreamIndex}", (stationName, tr.Title, tr.Artist, subfolder));
                        }
                    }
                }
                foreach (var stDef in radioIdx.Stations)
                {
                    IndexStationPool(byTrackKey, stDef.Name, stDef.Songs, string.Empty);
                    IndexStationPool(byTrackKey, stDef.Name, stDef.Jingles, "Jingles");
                    IndexStationPool(byTrackKey, stDef.Name, stDef.Talk, "Talk");
                    IndexStationPool(byTrackKey, stDef.Name, stDef.Adverts, "Adverts");
                    IndexStationPool(byTrackKey, stDef.Name, stDef.MusicBeds, "Music Beds");
                }
                foreach (var pod in radioIdx.Podcasts)
                {
                    foreach (var ep in pod.Episodes)
                    {
                        byTrackKey.TryAdd(ep.Key, ($"Podcast: {pod.Name}", ep.Title, string.Empty, string.Empty));
                    }
                }
                var groupNames = NextJson.LoadOrDefault(_paths.GroupNamesFile, () => new GroupNamesDto());
                groupNames.Groups.TryGetValue(Path.GetFullPath(target).ToLowerInvariant(), out var userGroups);
                var advertNames = NextJson.LoadOrDefault(_paths.AdvertNamesFile, () => new AdvertNamesDto());

                // Python awc_tool._insert_container: (group, track number) -> standalone AWC item carrying
                // that number; its first stream id links the cue markers to a track name.
                var tids = new Dictionary<(int Group, int Tid), AwcItem>();
                foreach (var it in scanResult.Items)
                {
                    if (it.TrackId is int tid)
                    {
                        tids.TryAdd((it.Group, tid), it);
                    }
                }

                string? ffmpeg = FfmpegLocator.FindFfmpeg(); // codec support per stream row (plan 3b)

                // Python awc_texts.numbers + read_titles: the game's text table names the track numbers
                // of single recordings and of the mix markers (data.rpf next to the archive).
                var wantedTids = new HashSet<int>();
                foreach (var it in scanResult.Items)
                {
                    if (it.TrackId is int tid)
                    {
                        wantedTids.Add(tid);
                    }
                    if (it.Cues is { Count: > 0 })
                    {
                        foreach (var c in it.Cues)
                        {
                            wantedTids.Add((int)c[1].GetInt64());
                        }
                    }
                }
                foreach (int n in wantedTids) _itemTrackNumbers.Add(n);
                if (wantedTids.Count > 0 && File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(target)) ?? string.Empty, "data.rpf")))
                {
                    foreach (var (tid, pair) in TextTableReader.ReadTitles(target, wantedTids))
                    {
                        _gameTitles[tid] = pair;
                    }
                }

                foreach (var item in scanResult.Items)
                {
                    foreach (var st in item.Streams)
                    {
                        var rec = _nameStore.Get(st.Id);
                        string trackKey = $"{item.BaseOffset}_{st.Index}";
                        byTrackKey.TryGetValue(trackKey, out var idxInfo);
                        string sidHex = $"{st.Id:X8}";
                        advertNames.Adverts.TryGetValue(sidHex, out string? adName);

                        string posLabel = userGroups is not null && userGroups.TryGetValue(item.Group.ToString(), out string? ug) && !string.IsNullOrWhiteSpace(ug)
                            ? $"Group {item.Group:D2} — {ug}"
                            : $"Group {item.Group:D2}";
                        string stLabel = !string.IsNullOrWhiteSpace(idxInfo.Station)
                            ? idxInfo.Station
                            : (!string.IsNullOrWhiteSpace(rec?.Station) ? rec.Station : "Unassigned");

                        string? openVi = OpenViStrings.Resolve(st.Id, item.Name);
                        string gameTitle = string.Empty;
                        string gameArtist = string.Empty;
                        if (item.TrackId is int gtid && _gameTitles.TryGetValue(gtid, out var gpair))
                        {
                            gameTitle = TextTableReader.Pretty(gpair.Title);
                            gameArtist = TextTableReader.Pretty(gpair.Artist);
                        }

                        string title = !string.IsNullOrWhiteSpace(idxInfo.Title) ? idxInfo.Title
                            : !string.IsNullOrWhiteSpace(rec?.Title) ? rec.Title
                            : !string.IsNullOrWhiteSpace(gameTitle) ? gameTitle
                            : !string.IsNullOrWhiteSpace(adName) ? adName
                            : !string.IsNullOrWhiteSpace(openVi) ? openVi
                            : $"{Path.GetFileNameWithoutExtension(target)}_{st.Index}_{sidHex}";
                        string artist = !string.IsNullOrWhiteSpace(idxInfo.Artist) ? idxInfo.Artist
                            : !string.IsNullOrWhiteSpace(rec?.Artist) ? rec.Artist
                            : gameArtist;
                        bool hasKnownName = !string.IsNullOrWhiteSpace(idxInfo.Title)
                            || !string.IsNullOrWhiteSpace(idxInfo.Artist)
                            || !string.IsNullOrWhiteSpace(rec?.Title)
                            || !string.IsNullOrWhiteSpace(rec?.Artist)
                            || !string.IsNullOrWhiteSpace(gameTitle)
                            || !string.IsNullOrWhiteSpace(adName)
                            || !string.IsNullOrWhiteSpace(openVi);

                        long itemLen = item.Length ?? 0;
                        var cueList = new List<(double, int, uint)>();
                        if (item.Cues is { Count: > 0 })
                        {
                            foreach (var c in item.Cues)
                            {
                                double t = c[0].GetDouble();
                                int val = (int)c[1].GetInt64();
                                uint link = tids.TryGetValue((item.Group, val), out var cand) && cand.Streams.Count > 0
                                    ? cand.Streams[0].Id
                                    : 0;
                                cueList.Add((t, val, link));
                            }
                        }
                        _allStreams.Add(new StreamRowItem
                        {
                            ContainerPath = target,
                            ContainerName = item.Name,
                            TrackId = item.TrackId,
                            BaseOffset = item.BaseOffset,
                            Length = itemLen,
                            StreamIndex = st.Index,
                            StreamId = st.Id,
                            PhysicalGroup = item.Group,
                            StationLabel = stLabel,
                            PositionLabel = posLabel,
                            GroupLabel = GroupByStation ? stLabel : posLabel,
                            ExportSubfolder = idxInfo.Subfolder ?? string.Empty,
                            Title = title,
                            Artist = artist,
                            HasKnownName = hasKnownName,
                            Cues = cueList,
                            Codec = st.Codec switch
                            {
                                RageConstants.OpusCodecId => "Opus",
                                0x00 or 0x01 => "PCM16",
                                0x02 => "Float32",
                                0x05 => "XMA2",
                                _ => $"0x{st.Codec:X2}",
                            },
                            ChannelsLabel = st.Channels == 1 ? "Mono" : "Stereo",
                            Kind = string.Equals(item.Kind, "bank", StringComparison.Ordinal) ? "bank" : "music",
                            Support = RageCodecMap.Support(st.Codec, ffmpeg),
                            DurationSeconds = st.Seconds,
                            SizeBytes = itemLen,
                            Headroom = st.Headroom,
                        });
                    }
                }
            }

            RefreshFilteredStreams();
            StatusText = $"Loaded {_allStreams.Count:N0} streams from {targets.Count} file(s) in {sw.Elapsed.TotalSeconds:F1} s.";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ScanPathsAsync", ex);
            StatusText = $"Error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    private CancellationToken BeginPlayLoad()
    {
        ClearActiveBranchHighlight();
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = new CancellationTokenSource();
        return _playCts.Token;
    }

    /// <summary>
    /// Builds the native playback provider for any stream row (plan 3b): Opus through the packet
    /// sources, PCM16 / Float32 natively from the 0x55 payload, XMA2 through the cached FFmpeg
    /// decode. Throws with the plan's codec states when a codec cannot be handled.
    /// </summary>
    private ISoundDataProvider CreateStreamProvider(StreamRowItem stream)
    {
        long? len = stream.Length > 0 ? stream.Length : null;

        if (string.Equals(stream.Kind, "bank", StringComparison.Ordinal))
        {
            var bank = new AwcBankFile(stream.ContainerPath, stream.BaseOffset, len);
            if (stream.StreamIndex < 0 || stream.StreamIndex >= bank.Streams.Count)
            {
                throw new AwcError("Bank stream index out of range.");
            }

            var st = bank.Streams[stream.StreamIndex];
            var (dataOff, dataSize) = bank.Data[stream.StreamIndex];
            switch (st.Codec)
            {
                case RageConstants.OpusCodecId:
                {
                    long frames = st.OpusChannels > 0 ? st.HeaderSamples / (uint)st.OpusChannels : st.HeaderSamples;
                    var pkt = new RawBankOpusPacketSource(stream.ContainerPath, dataOff, dataSize,
                        st.OpusChannels, st.Headroom, applyHeadroom: _settings.ApplyHeadroom, frameBudget: frames);
                    return new AwcOpusDataProvider(pkt, ownsSource: true);
                }
                case 0x00 or 0x02:
                {
                    var raw = ReadChunkBytes(stream.ContainerPath, dataOff, dataSize);
                    var pcmFormat = st.Codec == 0x00 ? PcmSampleFormat.S16Le : PcmSampleFormat.F32Le;
                    return new PcmStreamDataProvider(raw, pcmFormat, st.SampleRate, st.OpusChannels,
                        AudioPipelineConfig.HeadroomToLinearGain(st.Headroom));
                }
                case 0x05:
                {
                    if (FfmpegLocator.FindFfmpeg() is null)
                    {
                        throw new AwcError("XMA2 needs FFmpeg — ffmpeg was not found in the app folder or PATH.");
                    }

                    var raw = ReadChunkBytes(stream.ContainerPath, dataOff, dataSize);
                    string? cached = Xma2Decoder.DecodeToCachedFloat(stream.ContainerPath, dataOff, dataSize,
                        st.OpusChannels, st.SampleRate, st.HeaderSamples, raw);
                    if (cached is null)
                    {
                        throw new AwcError("XMA2 needs FFmpeg — ffmpeg was not found in the app folder or PATH.");
                    }

                    // The wrapper declares the decode output (rate / channels), so the cached
                    // float file plays at the stream's own format.
                    return new PcmStreamDataProvider(File.ReadAllBytes(cached), PcmSampleFormat.F32Le,
                        st.SampleRate, st.OpusChannels, AudioPipelineConfig.HeadroomToLinearGain(st.Headroom));
                }
                default:
                    throw new AwcError($"Unsupported codec: {st.CodecName}");
            }
        }

        var awc = new AwcFile(stream.ContainerPath, stream.BaseOffset, len);
        var pktSource = new MusicOpusPacketSource(awc, stream.StreamIndex, applyHeadroom: _settings.ApplyHeadroom);
        return new AwcOpusDataProvider(pktSource, ownsSource: true);
    }

    private static byte[] ReadChunkBytes(string path, long offset, long size)
    {
        var data = new byte[size];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Seek(offset, SeekOrigin.Begin);
        int total = 0;
        while (total < data.Length)
        {
            int n = fs.Read(data, total, data.Length - total);
            if (n == 0) break;
            total += n;
        }

        if (total < data.Length)
        {
            Array.Resize(ref data, Math.Max(0, total));
        }

        return data;
    }

    /// <summary>
    /// Loads the info drawer for the selected stream (plan section 6): typed stream fields, the
    /// full marker table (unknown hashes resolved through the name store), the chunk map and the
    /// raw 0xB2/0x5C hex — plus the waveform peaks and the marker/loop overlay for the timeline.
    /// </summary>
    private async Task LoadStreamInfoAsync(StreamRowItem? stream)
    {
        SelectedStreamInfo = null;
        WaveformPeaks = [];
        MarkerSeconds = [];
        MarkerKinds = [];
        HasLoopRegion = false;
        LoopRegionStart = LoopRegionEnd = 0;
        if (stream is null)
        {
            return;
        }

        var ct = _workCts?.Token ?? CancellationToken.None;
        try
        {
            var info = await Task.Run(() =>
            {
                long? len = stream.Length > 0 ? stream.Length : null;
                AwcStream st;
                AwcFile? awc = null;
                AwcBankFile? bank = null;
                if (string.Equals(stream.Kind, "bank", StringComparison.Ordinal))
                {
                    bank = new AwcBankFile(stream.ContainerPath, stream.BaseOffset, len);
                    st = bank.Streams[stream.StreamIndex];
                }
                else
                {
                    awc = new AwcFile(stream.ContainerPath, stream.BaseOffset, len);
                    st = awc.Streams[stream.StreamIndex];
                }

                string HeadroomText(short hr) => hr == 0 ? "—" : $"{-hr / 100.0:0.00} dB ({hr})";
                var markers = (awc?.Markers ?? bank?.Markers ?? new List<AwcMarker>())
                    .Select(m =>
                    {
                        string name = m.Name ?? NameStoreMarkerLabel(m.NameHash);
                        string value = m.Name == "trackid"
                            ? (m.Value >= 0 && m.Value < 1e7f ? ((int)Math.Round(m.Value)).ToString() : m.Value.ToString("0.##"))
                            : m.Name is "intro" or "outro" or "beat" or "dj"
                                ? m.Value.ToString("0.###")
                                : m.IsRegionStart ? "start" : m.IsRegionEnd ? "end" : m.Value.ToString("0.###");
                        return new StreamMarkerRow(name, value, $"{m.SampleOffset / 48000.0:0.000} s");
                    })
                    .ToList();

                return new
                {
                    Info = new StreamInfoRow
                    {
                        KindText = awc is not null ? "music" : "bank",
                        CodecText = stream.Codec + (stream.Support == AwcCodecSupport.NeedsFfmpeg ? " (needs FFmpeg)" : string.Empty),
                        ChannelsText = stream.ChannelsLabel,
                        RateText = $"{st.SampleRate} Hz",
                        SamplesText = st.HeaderSamples.ToString("N0"),
                        DurationText = StreamRowItem.FormatClock(st.EstimatedSeconds),
                        HeadroomText = HeadroomText(st.Headroom),
                        PeakText = AwcLoudness.ReplayGainTrackPeak(st) ?? "—",
                        LoopText = st.LoopEnd > st.LoopBegin
                            ? $"{st.LoopBegin:N0} – {st.LoopEnd:N0}"
                            : st.LoopPoint > 0 ? $"point {st.LoopPoint:N0}" : "—",
                        PlayText = st.PlayEnd > 0 || st.PlayBegin > 0
                            ? $"{st.PlayBegin} – {st.PlayEnd}"
                            : "—",
                        Markers = markers,
                        Chunks = st.Chunks.Select(c =>
                        {
                            string tn = AwcChunkData.TagName(c.Type);
                            string label = string.IsNullOrEmpty(tn) ? $"0x{c.Type:X2}" : $"0x{c.Type:X2} {tn}";
                            return new StreamChunkRow(label, $"0x{c.Offset:X}", $"{c.Size:N0}");
                        }).ToList(),
                        RawChunks = st.RawChunks.Select(c =>
                        {
                            string tn = AwcChunkData.TagName(c.Type);
                            string label = string.IsNullOrEmpty(tn) ? $"0x{c.Type:X2}" : $"0x{c.Type:X2} {tn}";
                            return new StreamRawChunkRow(
                                label,
                                $"{c.Data.Length:N0} B",
                                c.Data.Length == 0 ? string.Empty : Convert.ToHexString(c.Data.AsSpan(0, Math.Min(32, c.Data.Length))).ToLowerInvariant());
                        }).ToList(),
                    },
                    Stream = st,
                    Awc = awc,
                };
            }, ct);

            SelectedStreamInfo = info.Info;

            // Marker overlay + loop region on the timeline.
            var markers = info.Awc?.Markers ?? [];
            var seconds = new List<double>();
            var kinds = new List<double>();
            foreach (var m in markers)
            {
                seconds.Add(m.SampleOffset / 48000.0);
                kinds.Add(m.Name switch { "trackid" => 0, "beat" => 1, "intro" or "outro" => 2, "dj" => 3, _ => 4 });
            }

            MarkerSeconds = [.. seconds];
            MarkerKinds = [.. kinds];

            var st2 = info.Stream;
            if (st2.LoopEnd > st2.LoopBegin)
            {
                HasLoopRegion = true;
                LoopRegionStart = st2.LoopBegin / 48000.0;
                LoopRegionEnd = st2.LoopEnd / 48000.0;
            }
            else if (st2.LoopPoint > 0)
            {
                HasLoopRegion = true;
                LoopRegionStart = 0;
                LoopRegionEnd = st2.LoopPoint / 48000.0;
            }

            // Waveform peaks (async decode, capped so hour-long mixes stay responsive).
            double duration = Math.Max(stream.DurationSeconds, 0.1);
            if (duration <= 35 * 60)
            {
                var peaks = await Task.Run(() =>
                {
                    using var provider = CreateStreamProvider(stream);
                    const int bucketFrames = 4800; // 100 ms
                    var list = new List<double>((int)Math.Min(36_000, duration * 10) + 1);
                    var buf = new float[bucketFrames * 2];
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int got = provider.ReadBytes(buf);
                        if (got <= 0) break;
                        double peak = 0;
                        for (int i = 0; i < got; i++)
                        {
                            double a = Math.Abs(buf[i]);
                            if (a > peak) peak = a;
                        }

                        list.Add(Math.Min(1.0, peak));
                    }

                    return list.ToArray();
                }, ct);
                WaveformPeaks = peaks;
            }
        }
        catch (OperationCanceledException)
        {
            // superseded by another selection
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("LoadStreamInfo", ex);
            SelectedStreamInfo = new StreamInfoRow
            {
                CodecText = stream.Codec,
                KindText = stream.Kind,
                DurationText = stream.DurationText,
                HeadroomText = "—",
                Markers = [],
                Chunks = [],
                RawChunks = [],
            };
        }
    }

    /// <summary>Unknown marker hashes: the name store's title for that hash, else the raw hex.</summary>
    private string NameStoreMarkerLabel(uint nameHash)
    {
        var rec = _nameStore.Get(nameHash);
        return rec is { Title.Length: > 0 } ? rec.Title : $"0x{nameHash:X8}";
    }

    /// <summary>Seeks the active playback to a marker's second (clicking a marker on the timeline).</summary>
    public void SeekToMarker(double seconds)
    {
        if (!IsPlaying)
        {
            return;
        }

        SeekTo(Math.Max(0, seconds));
    }

    [RelayCommand]
    private async Task PlaySelectedStreamAsync()
    {
        var stream = SelectedStream ?? (SelectedStreamNode as StreamGroupNode)?.Children.FirstOrDefault();
        if (stream is null)
        {
            StatusText = "Select a stream to play.";
            CrashLogger.LogInfo("PlaySelectedStream: no stream selected.");
            return;
        }

        var ct = BeginPlayLoad();
        StatusText = $"Loading {stream.Title}…";
        try
        {
            CrashLogger.LogInfo($"Playing stream: '{stream.Title}' from {Path.GetFileName(stream.ContainerPath)} @ 0x{stream.BaseOffset:X} (idx={stream.StreamIndex}, len={stream.Length}, kind={stream.Kind}, codec={stream.Codec})");

            var provider = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return CreateStreamProvider(stream);
            }, ct);

            if (ct.IsCancellationRequested)
            {
                provider.Dispose();
                return;
            }

            ActiveStems.Clear();
            _audioHost.Play(provider, 0.0, ownsProvider: true);
            _activePlayingKey = $"stream:{stream.ContainerPath}:{stream.BaseOffset}:{stream.StreamIndex}";
            SeekMaximum = Math.Max(1.0, _audioHost.DurationSeconds);
            NowPlayingText = string.IsNullOrWhiteSpace(stream.Artist)
                ? stream.Title
                : $"{stream.Artist} – {stream.Title}";
            IsPlaying = true;
            StatusText = $"Playing: {NowPlayingText}";
            CrashLogger.LogInfo($"Started playback: {NowPlayingText} ({StreamRowItem.FormatClock(_audioHost.DurationSeconds)})");
        }
        catch (OperationCanceledException)
        {
            // Superseded by another track selection
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("PlaySelectedStream", ex);
            StatusText = $"Playback error: {ex.Message}";
        }
    }

    private static IAwcOpusPacketSource CreateScoreStemPacketSource(string archive, ScoreStemInfo st)
    {
        if (st.IsRawBankStream)
        {
            return new RawBankOpusPacketSource(archive, st.BaseOffset, st.Length, st.Channels, st.Headroom, applyHeadroom: true);
        }

        long? len = st.Length > 0 ? st.Length : null;
        var awc = new AwcFile(archive, st.BaseOffset, len);
        return new MusicOpusPacketSource(awc, st.StreamIndex, applyHeadroom: true);
    }

    [RelayCommand]
    private async Task PlaySelectedScoreStemAsync()
    {
        if (SelectedScoreStem is null)
        {
            StatusText = "Select a stem in the details pane first.";
            return;
        }

        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Audio archive (audio.rpf) not found.";
            return;
        }

        var st = SelectedScoreStem;
        var ct = BeginPlayLoad();
        StatusText = $"Loading stem {st.StemName}…";
        try
        {
            CrashLogger.LogInfo($"Playing single score stem: '{st.StemName}' (raw={st.IsRawBankStream}, off=0x{st.BaseOffset:X}, len={st.Length})");
            var provider = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var pkt = CreateScoreStemPacketSource(archive, st);
                return new AwcOpusDataProvider(pkt, ownsSource: true);
            }, ct);

            if (ct.IsCancellationRequested)
            {
                provider.Dispose();
                return;
            }

            ActiveStems.Clear();
            _audioHost.Play(provider, 0.0, ownsProvider: true);
            _activePlayingKey = $"stem:{st.BaseOffset}:{st.StreamIndex}";
            SeekMaximum = Math.Max(1.0, _audioHost.DurationSeconds);
            NowPlayingText = SelectedScorePiece is not null
                ? $"{SelectedScorePiece.Title} — {st.StemName}"
                : st.StemName;
            IsPlaying = true;
            StatusText = $"Playing stem: {NowPlayingText}";
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("PlaySelectedScoreStem", ex);
            StatusText = $"Stem playback error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveSelectedScoreStemAsync()
    {
        if (SelectedScoreStem is null || IsBusy) return;

        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Audio archive (audio.rpf) not found.";
            return;
        }

        var st = SelectedScoreStem;
        var fmt = ParseSelectedFormat();
        if (fmt == ExportFormat.AudacityLof) fmt = ExportFormat.Wav;

        BeginWork($"Saving score stem…");
        var ct = _workCts!.Token;
        try
        {
            Directory.CreateDirectory(OutputFolder);
            string ext = fmt switch
            {
                ExportFormat.Wav => ".wav",
                ExportFormat.Flac => ".flac",
                ExportFormat.Mp3 => ".mp3",
                _ => ".opus",
            };

            // Python awc_score_ui.save_streams: out/Score/<group_name>/<sub>/<title>_stems/NN_<stem>_<ID>.<ext>
            var piece = SelectedScorePiece;
            string groupDir = piece is not null ? ScoreEngine.GroupName(piece.Group) : "Score";
            string subDir = piece is not null ? piece.Subgroup : string.Empty;
            string titleDir = piece is not null ? piece.Title : "Stems";
            string stemsDir = Path.Combine(OutputFolder, "Score",
                ExportHelpers.SafeFileName(groupDir, "_"),
                ExportHelpers.SafeFileName(subDir, "_"),
                ExportHelpers.SafeFileName(titleDir, "_") + "_stems");
            Directory.CreateDirectory(stemsDir);
            string stemName = string.IsNullOrWhiteSpace(st.StemName) ? $"Stem_{st.Number}" : st.StemName;
            string stemLabel = ExportHelpers.SafeFileName(stemName, "STEM");
            string tagId = string.IsNullOrEmpty(st.StreamIdHex) ? string.Empty : "_" + st.StreamIdHex;
            string stemExt = fmt switch
            {
                ExportFormat.Wav => ".wav",
                ExportFormat.Flac => ".flac",
                ExportFormat.Mp3 => ".mp3",
                _ => ".opus",
            };
            string dst = Path.Combine(stemsDir, $"{st.Number ?? 1:D2}_{stemLabel}{tagId}{stemExt}");

            // Python awc_score_ui.save_streams tags: TITLE "<piece> – <stem>", ALBUM "<group> – <sub>",
            // COMMENT "<stream id hex>" or the piece's internal name.
            var stemTags = new Dictionary<string, string>
            {
                ["TITLE"] = piece is not null ? $"{piece.Title} \u2013 {stemName}" : stemName,
                ["ALBUM"] = piece is not null ? $"{groupDir} \u2013 {subDir}" : groupDir,
                ["COMMENT"] = !string.IsNullOrEmpty(st.StreamIdHex) ? st.StreamIdHex : (piece?.Name ?? string.Empty),
            };

            await Task.Run(async () =>
            {
                if (fmt == ExportFormat.Opus)
                {
                    if (st.IsRawBankStream)
                    {
                        using var raw = new RawBankOpusPacketSource(archive, st.BaseOffset, st.Length, st.Channels, st.Headroom, applyHeadroom: true);
                        raw.WriteOggOpus(dst, stemTags);
                    }
                    else
                    {
                        var awc = new AwcFile(archive, st.BaseOffset, st.Length > 0 ? st.Length : null);
                        awc.Extract(new Dictionary<int, string> { [st.StreamIndex] = dst }, null, ct,
                            tags: new Dictionary<int, IReadOnlyDictionary<string, string>> { [st.StreamIndex] = stemTags });
                    }
                }
                else if (fmt == ExportFormat.Wav)
                {
                    using var pkt = CreateScoreStemPacketSource(archive, st);
                    using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                    WavWriter.WriteFloat32(prov, dst, stemTags, p => Dispatcher.UIThread.Post(() => ProgressValue = p), ct);
                }
                else
                {
                    string? ffmpeg = FfmpegLocator.FindFfmpeg()
                        ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
                    string tmpWav = dst + ".tmp.wav";
                    try
                    {
                        using var pkt = CreateScoreStemPacketSource(archive, st);
                        using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                        WavWriter.WriteFloat32(prov, tmpWav, p => Dispatcher.UIThread.Post(() => ProgressValue = p * 0.7), ct);
                        await FfmpegLocator.ConvertWithFfmpegAsync(ffmpeg, tmpWav, dst, fmt,
                            stemTags.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value),
                            cancellationToken: ct);
                    }
                    finally
                    {
                        if (File.Exists(tmpWav)) File.Delete(tmpWav);
                    }
                }
            }, ct);

            StatusText = $"Saved stem: {dst}";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("SaveSelectedScoreStemAsync", ex);
            StatusText = $"Stem save error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    /// <summary>
    /// Returns the archive path that matches the loaded <see cref="_scoreCache"/> piece offsets,
    /// falling back to <see cref="ScoreArchivePath"/> only when no valid cache archive is known.
    /// </summary>
    private string ResolveScoreArchive()
    {
        if (!string.IsNullOrWhiteSpace(_scoreCache.ArchivePath) && File.Exists(_scoreCache.ArchivePath))
        {
            return _scoreCache.ArchivePath;
        }

        return !string.IsNullOrWhiteSpace(ScoreArchivePath) && File.Exists(ScoreArchivePath)
            ? ScoreArchivePath
            : string.Empty;
    }

    [RelayCommand]
    private async Task ScanScoreArchiveAsync()
    {
        if (IsBusy) return;
        string archive = !string.IsNullOrWhiteSpace(ScoreArchivePath) && File.Exists(ScoreArchivePath)
            ? ScoreArchivePath
            : (!string.IsNullOrWhiteSpace(RpfArchivePath) && File.Exists(RpfArchivePath) ? RpfArchivePath : _scoreCache.ArchivePath);
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Select audio.rpf first to read the interactive score.";
            return;
        }

        BeginWork($"Scanning interactive score in {Path.GetFileName(archive)}…");
        var ct = _workCts!.Token;
        try
        {
            var (doc, error) = await Task.Run(() =>
            {
                try
                {
                    // ScoreCatalogBuilder.Load scans, writes the score cache, and returns Python-parity
                    // piece dicts; ScoreEngine.LoadCache turns the cache into ScorePiece objects.
                    ScoreCatalogBuilder.Load(
                        archive,
                        _paths,
                        useCache: true,
                        progress: p => Dispatcher.UIThread.Post(() =>
                        {
                            ProgressValue = p;
                            StatusText = $"Scanning interactive score… {p:P0}";
                        }),
                        ct);
                    return (Doc: ScoreEngine.LoadCache(_paths), Error: (string?)null);
                }
                catch (ScoreCatalogBuilder.ScoreError ex)
                {
                    CrashLogger.LogError("Score scan", ex);
                    return (Doc: (ScoreCacheDocument?)null, Error: ex.Message);
                }
            }, ct);

            if (error is not null || doc is null)
            {
                if (!string.IsNullOrWhiteSpace(_scoreCache.ArchivePath) && File.Exists(_scoreCache.ArchivePath))
                {
                    ScoreArchivePath = _scoreCache.ArchivePath;
                }
                StatusText = $"Score scan failed ({Path.GetFileName(archive)}): {error}";
                return;
            }

            ScoreArchivePath = archive;
            _scoreCache = doc;
            RefreshFilteredScore();
            RefreshMissionList();
            StatusText = $"Read {doc.Pieces.Count:N0} score piece(s) from {Path.GetFileName(archive)}.";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ScanScoreArchiveAsync", ex);
            StatusText = $"Score scan error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    /// <summary>
    /// Imports the user's copy of OpenVI-CE's GTA6-StringsDatabase (GTA6/ArchiveItems/audio.txt) and renames the
    /// streams the game config did not name. The data stays in the user's AppData; credit stays in the cache and UI.
    /// </summary>
    public async Task ImportOpenViNamesAsync(string path)
    {
        if (IsBusy) return;
        BeginWork("Reading OpenVI-CE names…");
        try
        {
            int count = await Task.Run(() => OpenViStrings.Import(path, _paths));
            int renamed = 0;
            foreach (var s in _allStreams)
            {
                // only replace the synthesized "<file>_<index>_<sid>" title, never a user/credits/game name
                string suffix = $"_{s.StreamIndex}_{s.StreamIdHex}";
                if (!s.Title.EndsWith(suffix, StringComparison.Ordinal)) continue;
                string bankName = s.Title[..^suffix.Length];
                string? name = OpenViStrings.Resolve(s.StreamId, bankName);
                if (name is null) continue;
                s.Title = name;
                renamed++;
            }

            RefreshFilteredStreams();
            StatusText = count == 0
                ? "No audio.txt found in that folder. Pick the GTA6/ArchiveItems folder of the OpenVI-CE database."
                : $"Imported {count:N0} OpenVI-CE names; {renamed:N0} stream(s) renamed. Credit: {OpenViStrings.Credit}.";
            CrashLogger.LogInfo($"OpenVI-CE names: {count} imported, {renamed} streams renamed. Source {OpenViStrings.SourceUrl}");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ImportOpenViNamesAsync", ex);
            StatusText = $"OpenVI-CE import failed: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    public async Task ExportScorePacksAsync(string outputDir)
    {
        if (IsBusy || _scoreCache.Pieces.Count == 0)
        {
            StatusText = "No score pieces loaded to pack.";
            return;
        }
        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Select audio.rpf first to export .scorepak files.";
            return;
        }

        BeginWork("Exporting Android .scorepak files…");
        var ct = _workCts!.Token;
        try
        {
            var emptyRadio = new RadioIndexDocument();
            int written = await Task.Run(() => AndroidPackExporter.ExportAll(
                archive,
                emptyRadio,
                _scoreCache,
                outputDir,
                _paths,
                (p, msg) => Dispatcher.UIThread.Post(() =>
                {
                    ProgressValue = p;
                    StatusText = msg;
                }),
                ct,
                selectedPackIds: null), ct);

            // Mission branch mixes as one extra score pack (synthetic "branches" group): the
            // Android app mixes them on device with the same ScoreMixPlayer.
            var branches = (_missionCache?.Missions ?? [])
                .SelectMany(m => m.Branches)
                .GroupBy(b => b.Label + "\u0001" + string.Join("\u0001", b.Items))
                .Select(g => g.First())
                .Select(b => (b.Label, (IReadOnlyList<string>)b.Items))
                .ToList();
            if (branches.Count > 0)
            {
                written += await Task.Run(() => AndroidPackExporter.ExportBranchMixes(
                    archive, branches, _scoreCache.Pieces, outputDir,
                    (p, msg) => Dispatcher.UIThread.Post(() =>
                    {
                        ProgressValue = p;
                        StatusText = msg;
                    }), ct), ct);
            }

            StatusText = $"Exported {written} .scorepak file(s) to {outputDir}.";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException) { StatusText = I18n.Tr("st_cancelled"); }
        catch (Exception ex) { StatusText = $"Score pack export error: {ex.Message}"; }
        finally { EndWork(); }
    }

    public void RenameStream(StreamRowItem stream, string title, string artist)
    {
        var prev = _nameStore.Get(stream.StreamId);
        _nameStore.Set(stream.StreamId, title.Trim(), artist.Trim(), prev?.Station ?? stream.StationLabel);
        _nameStore.Save();
        ApplyNamesToLoadedStreams();
        StatusText = $"Updated name for {stream.StreamIdHex}.";
    }

    public void RemoveStreamName(StreamRowItem stream)
    {
        _nameStore.Tracks.Remove(NameStore.Key(stream.StreamId));
        _nameStore.Save();
        stream.Title = $"Stream {stream.StreamIndex} ({stream.StreamIdHex})";
        stream.Artist = string.Empty;
        RefreshFilteredStreams();
        StatusText = $"Removed saved name for {stream.StreamIdHex}.";
    }

    public void RenameGroup(StreamGroupNode groupNode, string newName)
    {
        string clean = newName.Trim();
        if (string.IsNullOrEmpty(clean)) return;
        var gDto = NextJson.LoadOrDefault(_paths.GroupNamesFile, () => new GroupNamesDto());
        foreach (var s in groupNode.Children)
        {
            string key = Path.GetFullPath(s.ContainerPath).ToLowerInvariant();
            if (!gDto.Groups.TryGetValue(key, out var map)) gDto.Groups[key] = map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            map[s.PhysicalGroup.ToString()] = clean;
            s.StationLabel = clean;
            s.GroupLabel = clean;
        }
        NextJson.Save(_paths.GroupNamesFile, gDto);
        RefreshFilteredStreams();
        StatusText = $"Renamed group to '{clean}'.";
    }

    [RelayCommand]
    private void ClearList()
    {
        if (IsBusy) return;
        _audioHost.Stop();
        IsPlaying = false;
        _allStreams.Clear();
        FilteredStreams.Clear();
        StreamTreeNodes.Clear();
        SelectedStream = null;
        StreamSummaryText = string.Empty;
        StatusText = I18n.Tr("st_ready");
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(OutputFolder))
        {
            Directory.CreateDirectory(OutputFolder);
            PlatformLauncher.OpenPathOrUrl(OutputFolder);
        }
    }

    [RelayCommand]
    private async Task ExtractStationLogosAsync()
    {
        if (IsBusy) return;
        string ttpf = !string.IsNullOrWhiteSpace(RpfArchivePath)
            ? Awc.Plugin.Rage.Textures.StationLogoCatalog.FindPool(RpfArchivePath)
            : string.Empty;
        if (string.IsNullOrWhiteSpace(ttpf))
        {
            string? firstRpf = _allStreams.Select(s => s.ContainerPath).FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(firstRpf))
            {
                ttpf = Awc.Plugin.Rage.Textures.StationLogoCatalog.FindPool(firstRpf);
            }
        }
        if (string.IsNullOrWhiteSpace(ttpf) || !File.Exists(ttpf))
        {
            StatusText = "ttdb_ui.ttpf not found alongside audio.rpf.";
            return;
        }

        BeginWork("Extracting station logos from ttdb_ui.ttpf…");
        try
        {
            int count = await Task.Run(() => Awc.Plugin.Rage.Textures.StationLogoCatalog.ExtractMissingLogos(
                ttpf, _paths, p => Dispatcher.UIThread.Post(() => ProgressValue = p)), _workCts!.Token);
            StatusText = count > 0 ? $"Extracted {count} station logo(s)." : "All station logos are already extracted.";
        }
        catch (Exception ex)
        {
            StatusText = $"Logo extraction error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    [RelayCommand]
    private async Task ExportBranchMixAsync()
    {
        if (BranchSequenceItems.Count == 0 || IsBusy)
        {
            StatusText = "No branch items to export.";
            return;
        }

        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Audio archive (audio.rpf) not found for branch export.";
            return;
        }

        var fmt = ParseSelectedFormat();
        if (fmt is ExportFormat.Opus or ExportFormat.AudacityLof) fmt = ExportFormat.Wav;

        BeginWork($"Exporting branch mix ({SelectedBranch?.Label ?? "Custom"})…");
        var ct = _workCts!.Token;
        try
        {
            Directory.CreateDirectory(OutputFolder);
            string branchSub = !string.IsNullOrWhiteSpace(_activeBranchContextName)
                ? _activeBranchContextName
                : (SelectedTabIndex == 1
                    ? (!string.IsNullOrWhiteSpace(SelectedScorePiece?.Subgroup)
                        ? SelectedScorePiece.Subgroup
                        : (SelectedScoreNode is ScoreGroupNode sgn ? sgn.Name : SelectedScorePiece?.Title ?? string.Empty))
                    : (!string.IsNullOrWhiteSpace(SelectedMission?.ScoreSubgroup)
                        ? SelectedMission.ScoreSubgroup
                        : SelectedMission?.Name ?? string.Empty));
            string branchLabel = (SelectedBranch?.Label ?? "Custom").Replace('\u2014', '-').Replace('\u2013', '-');
            string baseName = SanitizeFileName(string.IsNullOrWhiteSpace(branchSub)
                ? $"Branch - {branchLabel}"
                : $"{branchSub} - {branchLabel}");
            string ext = fmt switch
            {
                ExportFormat.Flac => ".flac",
                ExportFormat.Mp3 => ".mp3",
                _ => ".wav",
            };
            string dst = Path.Combine(OutputFolder, baseName + ext);

            await Task.Run(async () =>
            {
                var byId = _scoreCache.Pieces.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
                var byName = new Dictionary<string, ScorePiece>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in _scoreCache.Pieces)
                {
                    if (!string.IsNullOrWhiteSpace(p.Name)) byName.TryAdd(p.Name, p);
                    if (!string.IsNullOrWhiteSpace(p.Title)) byName.TryAdd(p.Title, p);
                }

                var transitionMode = ParseSelectedTransitionMode();
                var segments = new List<BranchSegment>();
                var chapters = new List<FfmpegLocator.FfmpegChapter>();
                foreach (string token in BranchSequenceItems.Select(r => r.Token).ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    if (token == MissionMixEngine.SilenceToken)
                    {
                        segments.Add(new BranchSegment("Pause", TimeSpan.FromSeconds(2.0)));
                        continue;
                    }
                    if (!byId.TryGetValue(token, out var piece) && !byName.TryGetValue(token, out piece)) continue;
                    if (piece.Parts.Count == 0 && piece.Stems.Count == 0) continue;
                    int bpb = piece.Parts.FirstOrDefault()?.BeatsPerBar ?? 4;
                    segments.Add(new BranchSegment(
                        piece.Title,
                        CreateScorePieceProvider(archive, piece),
                        ownsProvider: true,
                        bpm: piece.Bpm,
                        beatsPerBar: bpb));
                }

                if (segments.Count == 0) throw new InvalidOperationException("No playable segments in branch.");

                // Python awc_score_ui.export_branch_mix: title="<branch_sub> — <branch label>",
                // album="<branch_sub>", chapters one per item ("Pause (BPM Transition)" for _SILENCE_).
                var mixTags = new Dictionary<string, string>
                {
                    ["title"] = string.IsNullOrWhiteSpace(branchSub)
                        ? (SelectedBranch?.Label ?? "Mix")
                        : $"{branchSub} \u2014 {SelectedBranch?.Label ?? "Mix"}",
                    ["album"] = branchSub,
                };

                using var seq = new SequentialBranchDataProvider(segments, transitionMode);
                for (int si = 0; si < segments.Count; si++)
                {
                    double startSec = seq.GetSegmentStartSeconds(si);
                    double endSec = si + 1 < segments.Count
                        ? seq.GetSegmentStartSeconds(si + 1)
                        : seq.Length / (2.0 * AudioPipelineConfig.DefaultSampleRate);
                    string chLabel = segments[si].IsSilence ? "Pause (BPM Transition)" : segments[si].Label;
                    chapters.Add(new FfmpegLocator.FfmpegChapter(startSec, Math.Max(startSec, endSec), chLabel));
                }
                if (fmt == ExportFormat.Wav)
                {
                    var cuePoints = chapters.Select(c => (c.StartSeconds, c.Title)).ToList();
                    byte[]? cueChunks = AwcExportMetadata.BuildCueChunks(cuePoints, AudioPipelineConfig.DefaultSampleRate);
                    WavWriter.WriteFloat32(seq, dst, mixTags, p => Dispatcher.UIThread.Post(() => ProgressValue = p), ct, cueChunks);
                }
                else
                {
                    string? ffmpeg = FfmpegLocator.FindFfmpeg()
                        ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
                    string tmpWav = dst + ".tmp.wav";
                    try
                    {
                        WavWriter.WriteFloat32(seq, tmpWav, p => Dispatcher.UIThread.Post(() => ProgressValue = p * 0.7), ct);
                        await FfmpegLocator.ConvertWithFfmpegAsync(ffmpeg, tmpWav, dst, fmt, mixTags,
                            chapters: chapters,
                            cancellationToken: ct);
                    }
                    finally
                    {
                        if (File.Exists(tmpWav)) File.Delete(tmpWav);
                    }
                }
            }, ct);

            StatusText = $"Saved branch mix: {dst}";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ExportBranchMixAsync", ex);
            StatusText = $"Branch export error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    private readonly Lock _scoreAutomationLock = new();
    private string _scoreAutomationArchive = string.Empty;
    private Dictionary<uint, List<ScoreGainCurve>>? _scoreClipCurves;
    private Dictionary<uint, List<ScoreFilterMod>>? _scoreClipFilters;

    private (Dictionary<uint, List<ScoreGainCurve>>? Curves, Dictionary<uint, List<ScoreFilterMod>>? Filters) GetScoreAutomation(string archive)
    {
        lock (_scoreAutomationLock)
        {
            if (string.Equals(_scoreAutomationArchive, archive, StringComparison.OrdinalIgnoreCase))
            {
                return (_scoreClipCurves, _scoreClipFilters);
            }

            try
            {
                var cfg = new ScoreCatalogBuilder.Config(archive);
                _scoreClipCurves = ScoreCatalogBuilder.LoadAllClipCurves(cfg, archive);
                _scoreClipFilters = ScoreCatalogBuilder.LoadAllClipFilters(cfg);
                _scoreAutomationArchive = archive;
                CrashLogger.LogInfo(
                    $"Loaded score automation for '{Path.GetFileName(archive)}': " +
                    $"{_scoreClipCurves.Count} curve handles, {_scoreClipFilters.Count} filtered clips.");
            }
            catch (Exception ex)
            {
                _scoreClipCurves = null;
                _scoreClipFilters = null;
                _scoreAutomationArchive = archive;
                CrashLogger.LogError("GetScoreAutomation", ex);
            }

            return (_scoreClipCurves, _scoreClipFilters);
        }
    }

    private SoundFlow.Interfaces.ISoundDataProvider CreateScorePieceProvider(
        string archive,
        ScorePiece piece,
        List<StemToggleItem>? toggles = null,
        CancellationToken cancellationToken = default)
    {
        if (!piece.IsDirectCopy && piece.Parts.Count > 0)
        {
            var (clipCurves, clipFilters) = GetScoreAutomation(archive);
            var timeline = new ScoreTimelineDataProvider(
                archive,
                piece,
                cancellationToken,
                ScoreFlatHeadroom,
                clipCurves,
                clipFilters);
            if (toggles is not null && timeline.Lanes.Count > 1)
            {
                foreach (var lane in timeline.Lanes)
                {
                    toggles.Add(new StemToggleItem(lane.Name, timelineLane: lane));
                }
            }
            return timeline;
        }

        var uniqueStems = piece.Stems
            .Where(s => s.BaseOffset > 0)
            .GroupBy(s => (s.BaseOffset, s.StreamIndex))
            .Select(g => g.First())
            .Take(16)
            .ToList();

        if (uniqueStems.Count == 0)
        {
            throw new InvalidOperationException($"Score piece '{piece.Title}' has no playable offsets.");
        }

        if (uniqueStems.Count == 1)
        {
            var pkt = CreateScoreStemPacketSource(archive, uniqueStems[0]);
            return new AwcOpusDataProvider(pkt, ownsSource: true);
        }

        var channels = new List<StemChannel>();
        foreach (var st in uniqueStems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pkt = CreateScoreStemPacketSource(archive, st);
            var prov = new AwcOpusDataProvider(pkt, ownsSource: true);
            var ch = new StemChannel(string.IsNullOrWhiteSpace(st.StemName) ? $"Stem {channels.Count + 1}" : st.StemName, prov, isEnabled: true, ownsProvider: true);
            channels.Add(ch);
            toggles?.Add(new StemToggleItem(ch.Name, channel: ch));
        }
        return new MultiStemDataProvider(channels);
    }

    [RelayCommand]
    private async Task PlaySelectedScorePieceAsync()
    {
        var piece = SelectedScorePiece;
        if (piece is null)
        {
            StatusText = "Select a score piece to play.";
            CrashLogger.LogInfo("PlaySelectedScorePiece: no score piece selected.");
            return;
        }

        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Audio archive (audio.rpf) not found for score playback.";
            CrashLogger.LogInfo($"PlaySelectedScorePiece: archive not found ('{archive}').");
            return;
        }

        if (piece.Stems.Count == 0 && piece.Parts.Count == 0)
        {
            StatusText = $"Score piece '{piece.Title}' has no audio stems.";
            CrashLogger.LogInfo($"PlaySelectedScorePiece: '{piece.Title}' has 0 stems.");
            return;
        }

        var ct = BeginPlayLoad();
        StatusText = $"Loading score: {piece.Title}…";
        try
        {
            CrashLogger.LogInfo($"Playing score piece: '{piece.Title}' (parts={piece.Parts.Count}, stems={piece.Stems.Count}, copy={piece.IsDirectCopy}) from {Path.GetFileName(archive)}");
            var toggles = new List<StemToggleItem>();
            var provider = await Task.Run(() => CreateScorePieceProvider(archive, piece, toggles, ct), ct);

            if (ct.IsCancellationRequested)
            {
                provider.Dispose();
                return;
            }

            ActiveStems.Clear();
            foreach (var t in toggles) ActiveStems.Add(t);
            _audioHost.Play(provider, 0.0, ownsProvider: true);

            _activePlayingKey = $"score:{piece.Id}";
            SeekMaximum = Math.Max(1.0, _audioHost.DurationSeconds);
            NowPlayingText = string.IsNullOrWhiteSpace(piece.Subgroup)
                ? piece.Title
                : $"{piece.Subgroup} – {piece.Title}";
            IsPlaying = true;
            StatusText = $"Playing score: {NowPlayingText}";
            CrashLogger.LogInfo($"Started score playback: {NowPlayingText} ({StreamRowItem.FormatClock(_audioHost.DurationSeconds)})");
        }
        catch (OperationCanceledException)
        {
            // Superseded by another track selection
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("PlaySelectedScorePiece", ex);
            StatusText = $"Score playback error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        string desiredKey = SelectedTabIndex == 1 && SelectedScorePiece is not null
            ? $"score:{SelectedScorePiece.Id}"
            : SelectedStream is not null
                ? $"stream:{SelectedStream.ContainerPath}:{SelectedStream.BaseOffset}:{SelectedStream.StreamIndex}"
                : string.Empty;

        bool sameItem = string.IsNullOrEmpty(desiredKey) || desiredKey == _activePlayingKey;

        if (sameItem && _audioHost.IsPlaying)
        {
            _audioHost.Pause();
            IsPlaying = false;
            StatusText = I18n.Tr("st_paused");
            CrashLogger.LogInfo("Playback paused.");
            return;
        }

        if (sameItem && _audioHost.IsPaused)
        {
            _audioHost.Resume();
            IsPlaying = true;
            StatusText = I18n.Tr("st_playing");
            CrashLogger.LogInfo("Playback resumed.");
            return;
        }

        if (SelectedTabIndex == 1 && SelectedScorePiece is not null)
        {
            _ = PlaySelectedScorePieceAsync();
        }
        else if (SelectedStream is not null || SelectedStreamNode is StreamGroupNode)
        {
            _ = PlaySelectedStreamAsync();
        }
        else if (SelectedScorePiece is not null)
        {
            _ = PlaySelectedScorePieceAsync();
        }
        else
        {
            StatusText = "Select a stream or score piece to play.";
            CrashLogger.LogInfo("Play clicked with nothing selected.");
        }
    }

    [RelayCommand]
    private void StopPlayback()
    {
        _playCts?.Cancel();
        ClearActiveBranchHighlight();
        _audioHost.Stop();
        _activePlayingKey = string.Empty;
        IsPlaying = false;
        SeekPosition = 0;
        TimeDisplay = "0:00 / 0:00";
        StatusText = I18n.Tr("st_ready");
        CrashLogger.LogInfo("Playback stopped.");
    }

    private void ClearActiveBranchHighlight()
    {
        _activeBranchProvider = null;
        _activeBranchRowIndices.Clear();
        foreach (var row in BranchSequenceItems)
        {
            row.IsPlaying = false;
        }
    }

    private void UpdateActiveBranchHighlight()
    {
        var prov = _activeBranchProvider;
        if (prov is null || prov.IsDisposed) return;

        int segIdx = prov.CurrentSegmentIndex;
        int activeRow = segIdx >= 0 && segIdx < _activeBranchRowIndices.Count
            ? _activeBranchRowIndices[segIdx]
            : -1;

        for (int i = 0; i < BranchSequenceItems.Count; i++)
        {
            BranchSequenceItems[i].IsPlaying = (i == activeRow);
        }

        if (segIdx >= 0 && segIdx < prov.Segments.Count)
        {
            string segName = activeRow >= 0 && activeRow < BranchSequenceItems.Count
                ? BranchSequenceItems[activeRow].DisplayText
                : prov.Segments[segIdx].Label;
            NowPlayingText = $"Branch: {_activeBranchLabel}  •  {segName}  ({segIdx + 1}/{prov.Segments.Count})";
        }
    }

    [RelayCommand]
    private void CycleTimeDisplayMode()
    {
        _timeDisplayMode = (_timeDisplayMode + 1) % 3;
        UpdateTimeDisplay(_audioHost.HasTrack ? _audioHost.PositionSeconds : SeekPosition, _audioHost.HasTrack ? _audioHost.DurationSeconds : SeekMaximum);
    }

    public void SeekTo(double seconds) => _audioHost.Seek(seconds);

    [RelayCommand]
    private void ToggleTheme()
    {
        _settings.Theme = ThemeService.Toggle();
        SaveSettings();
    }

    [RelayCommand]
    private void CancelWork() => _workCts?.Cancel();

    [RelayCommand]
    private void OpenDataFolder() => PlatformLauncher.OpenPathOrUrl(_paths.NextRoot);

    [RelayCommand]
    private void OpenLogFile()
    {
        if (!string.IsNullOrEmpty(CrashLogger.LogFilePath) && File.Exists(CrashLogger.LogFilePath))
        {
            PlatformLauncher.OpenPathOrUrl(CrashLogger.LogFilePath);
        }
        else
        {
            PlatformLauncher.OpenPathOrUrl(_paths.LogsDir);
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        CrashLogger.ClearBuffer();
        LogText = string.Empty;
    }

    [RelayCommand]
    private void OpenUpstreamRepo() =>
        PlatformLauncher.OpenPathOrUrl("https://github.com/Albotterin/AWC_from_RPF9_Extractor");

    [RelayCommand]
    private void OpenCreditsFile()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string cand = Path.Combine(dir, "CREDITS.md");
            if (File.Exists(cand))
            {
                PlatformLauncher.OpenPathOrUrl(cand);
                return;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        PlatformLauncher.OpenPathOrUrl("https://github.com/Albotterin/AWC_from_RPF9_Extractor");
    }

    public void RefreshLogText()
    {
        LogText = string.Join(Environment.NewLine, CrashLogger.GetRecentLines());
    }

    public void RefreshAudioDebug()
    {
        var snap = _audioHost.GetDebugSnapshot();
        DebugPeakLeft = Math.Clamp(snap.PeakLeft, 0.0f, 1.0f);
        DebugPeakRight = Math.Clamp(snap.PeakRight, 0.0f, 1.0f);
        DebugMeterLeftText = $"{snap.RmsLeftDb:F1} dBFS (pk {snap.PeakLeft:F2})";
        DebugMeterRightText = $"{snap.RmsRightDb:F1} dBFS (pk {snap.PeakRight:F2})";
        DebugDeviceHeader = $"{snap.DeviceName}" + (snap.IsDefaultDevice ? "  (Default)" : string.Empty);
        SpectrumText = snap.Spectrum is { Count: > 0 }
            ? string.Join(' ', snap.Spectrum.Select(v => new[] { '▁', '▂', '▃', '▄', '▅', '▆', '▇', '█' }[Math.Clamp((int)(v * 7.99), 0, 7)]))
            : string.Empty;

        DebugPipelineRows.Clear();
        DebugPipelineRows.Add(new ToolDebugRow("BACKEND", snap.Backend));
        DebugPipelineRows.Add(new ToolDebugRow("DEVICE STATE", snap.IsDeviceRunning ? "Running" : "Idle"));
        DebugPipelineRows.Add(new ToolDebugRow("OUTPUT FORMAT", snap.PipelineFormat));
        DebugPipelineRows.Add(new ToolDebugRow("PLAYER STATE", snap.PlaybackState));
        DebugPipelineRows.Add(new ToolDebugRow("DATA PROVIDER", snap.ProviderName));
        DebugPipelineRows.Add(new ToolDebugRow("CALLBACK BUFFER", snap.LastCallbackFrames > 0 ? $"{snap.LastCallbackFrames} frames ({snap.LastCallbackFrames / 48.0:F1} ms)" : "—"));
        DebugPipelineRows.Add(new ToolDebugRow("POSITION (SAMPLES)", $"{snap.PositionSamples:N0}"));
        DebugPipelineRows.Add(new ToolDebugRow("VOLUME", $"{snap.Volume * 100:F0}%"));
        DebugPipelineRows.Add(new ToolDebugRow("CLIPPING", snap.Clipped ? "YES (Soft-limited)" : "None"));

        if (DebugSupportedFormats.Count != snap.SupportedFormats.Count)
        {
            DebugSupportedFormats.Clear();
            foreach (var f in snap.SupportedFormats)
            {
                DebugSupportedFormats.Add(f);
            }
        }
    }

    [RelayCommand]
    private void ReimportLegacyData()
    {
        var rec = LegacyDataMigrator.RunIfNeeded(_paths, force: true);
        _nameStore.Load();
        LoadCachedScoreAndMissions();
        ApplyNamesToLoadedStreams();
        if (rec is { MigratedItems.Count: > 0 })
        {
            string details = string.Join(", ", rec.MigratedItems);
            CrashLogger.LogInfo($"Legacy migration completed: {details}");
            StatusText = $"Migrated {rec.MigratedItems.Count} file group(s): {details}";
        }
        else
        {
            StatusText = "No legacy Python AWC-Tool data found.";
        }
    }

    [RelayCommand]
    private async Task ReadNamesFromGameFilesAsync()
    {
        var rpfTargets = _allStreams
            .Select(s => s.ContainerPath)
            .Where(p => !string.IsNullOrWhiteSpace(p) && p.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => Path.GetFileName(p).Equals("audio.rpf", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!string.IsNullOrWhiteSpace(ScoreArchivePath) && File.Exists(ScoreArchivePath) &&
            !rpfTargets.Contains(ScoreArchivePath, StringComparer.OrdinalIgnoreCase))
        {
            rpfTargets.Insert(0, ScoreArchivePath);
        }

        if (rpfTargets.Count == 0)
        {
            StatusText = "Select or scan an audio.rpf first.";
            return;
        }

        BeginWork("Reading names from game files…");
        try
        {
            var wanted = _allStreams.Select(s => s.StreamId).ToHashSet();
            var ct = _workCts!.Token;
            var allResolved = new Dictionary<uint, string>();

            await Task.Run(() =>
            {
                int idx = 0;
                foreach (string rpf in rpfTargets)
                {
                    ct.ThrowIfCancellationRequested();
                    idx++;
                    string name = Path.GetFileName(rpf);
                    Dispatcher.UIThread.Post(() =>
                    {
                        ProgressValue = (double)(idx - 1) / rpfTargets.Count;
                        StatusText = $"Reading config names from {name} ({idx}/{rpfTargets.Count})…";
                    });

                    var blobs = GameConfigReader.InflateConfigStreams(rpf);
                    var strings = GameConfigReader.ExtractConfigStrings(blobs);
                    var resolved = GameConfigReader.ResolveStreamIds(strings, wanted);
                    CrashLogger.LogInfo($"GameConfigReader({name}): {blobs.Count} zlib blocks, {strings.Count} strings, {resolved.Count} stream matches");
                    foreach (var (sid, title) in resolved)
                    {
                        allResolved.TryAdd(sid, title);
                    }

                    // Also check for sibling data.rpf and apply PRD0 text table titles (matching awc_tool.py)
                    string? dir = Path.GetDirectoryName(rpf);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        string dataRpf = Path.Combine(dir, "data.rpf");
                        if (File.Exists(dataRpf) && name.Equals("audio.rpf", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                var wantedTids = _allStreams
                                    .Where(s => s.TrackId is > 0)
                                    .Select(s => s.TrackId!.Value)
                                    .Distinct()
                                    .ToArray();
                                if (wantedTids.Length > 0)
                                {
                                    var textTable = TextTableReader.ReadTitles(rpf, wantedTids);
                                    int applied = 0;
                                    foreach (var s in _allStreams)
                                    {
                                        if (s.TrackId is > 0 && textTable.TryGetValue(s.TrackId.Value, out var tinfo))
                                        {
                                            var prev = _nameStore.Get(s.StreamId);
                                            string title = !string.IsNullOrWhiteSpace(tinfo.Title) ? tinfo.Title : (prev?.Title ?? string.Empty);
                                            string artist = !string.IsNullOrWhiteSpace(tinfo.Artist) ? tinfo.Artist : (prev?.Artist ?? string.Empty);
                                            _nameStore.Set(s.StreamId, title, artist, prev?.Station ?? string.Empty);
                                            applied++;
                                        }
                                    }
                                    CrashLogger.LogInfo($"TextTableReader(data.rpf): {textTable.Count:N0} text entries loaded, {applied:N0} applied");
                                }
                            }
                            catch (Exception tex)
                            {
                                CrashLogger.LogError("TextTableReader(data.rpf)", tex);
                            }
                        }
                    }
                }
            }, ct);

            foreach (var (sid, title) in allResolved)
            {
                var existing = _nameStore.Get(sid);
                if (existing is null || string.IsNullOrWhiteSpace(existing.Title))
                {
                    _nameStore.Set(sid, title, existing?.Artist ?? string.Empty, existing?.Station ?? string.Empty);
                }
            }
            _nameStore.Save();
            ApplyNamesToLoadedStreams();
            StatusText = $"Resolved {allResolved.Count:N0} stream names from {rpfTargets.Count} game archive(s).";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ReadNamesFromGameFilesAsync", ex);
            StatusText = $"Name read error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    public async Task ImportNamesFromFileAsync(string path)
    {
        try
        {
            var knownIds = _allStreams.Select(s => s.StreamId).ToList();
            var (matched, skipped) = await Task.Run(() => _nameStore.ImportFile(path, knownIds));
            _nameStore.Save();
            ApplyNamesToLoadedStreams();
            StatusText = $"Imported {matched} name(s) ({skipped} skipped).";
        }
        catch (Exception ex)
        {
            StatusText = $"Import error: {ex.Message}";
        }
    }

    public async Task<bool> TryDownloadAndImportCreditsAsync()
    {
        BeginWork("Downloading Rockstar credits page…");
        try
        {
            string html = await CreditsMatcher.DownloadAsync(cancellationToken: _workCts!.Token);
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.CreditsCacheFile)!);
            await File.WriteAllTextAsync(_paths.CreditsCacheFile, html, _workCts.Token);
            ApplyCreditsHtml(html);
            return true;
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("TryDownloadAndImportCreditsAsync", ex);
            StatusText = $"Online credits download failed ({ex.Message}) — pick a saved credits HTML file.";
            return false;
        }
        finally
        {
            EndWork();
        }
    }

    public async Task ImportCreditsHtmlAsync(string htmlPath)
    {
        try
        {
            string html = await File.ReadAllTextAsync(htmlPath);
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.CreditsCacheFile)!);
            await File.WriteAllTextAsync(_paths.CreditsCacheFile, html);
            ApplyCreditsHtml(html);
        }
        catch (Exception ex)
        {
            StatusText = $"Credits import error: {ex.Message}";
        }
    }

    private void ApplyCreditsHtml(string html)
    {
        var songs = CreditsMatcher.Parse(html);
        var wanted = _allStreams.Select(s => s.StreamId).ToHashSet();
        var exact = CreditsMatcher.Match(songs, wanted);

        // Also run fuzzy MatchNames against any raw internal names already in NameStore
        var rawNames = new Dictionary<uint, string>();
        foreach (var s in _allStreams)
        {
            if (!exact.ContainsKey(s.StreamId))
            {
                var prev = _nameStore.Get(s.StreamId);
                if (prev is not null && !string.IsNullOrWhiteSpace(prev.Title) && string.IsNullOrWhiteSpace(prev.Artist))
                {
                    rawNames.TryAdd(s.StreamId, prev.Title);
                }
            }
        }
        var fuzzy = rawNames.Count > 0 ? CreditsMatcher.MatchNames(songs, exact, rawNames) : [];

        int applied = 0;
        var discoveredStations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sid, song) in exact.Concat(fuzzy))
        {
            var prev = _nameStore.Get(sid);
            string title = !string.IsNullOrWhiteSpace(prev?.Title) && !string.IsNullOrWhiteSpace(prev.Artist) ? prev.Title : song.Title;
            string artist = !string.IsNullOrWhiteSpace(prev?.Artist) ? prev.Artist : song.Artist;
            string station = !string.IsNullOrWhiteSpace(prev?.Station) ? prev.Station : song.Station;
            _nameStore.Set(sid, title, artist, station);
            if (!string.IsNullOrWhiteSpace(song.Station)) discoveredStations.Add(song.Station);
            applied++;
        }

        if (discoveredStations.Count > 0)
        {
            NameStore.SaveStations(discoveredStations.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        }

        _nameStore.Save();
        ApplyNamesToLoadedStreams();
        StatusText = $"Matched {applied} song(s) ({exact.Count} exact, {fuzzy.Count} fuzzy) from credits page.";
    }

    [RelayCommand]
    private async Task PlayBranchSequenceAsync()
    {
        if (BranchSequenceItems.Count == 0)
        {
            StatusText = "No branch items to play. Select a score subgroup or mission preset first.";
            CrashLogger.LogInfo("PlayBranchSequence: BranchSequenceItems is empty.");
            return;
        }

        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Audio archive (audio.rpf) not found for branch playback.";
            CrashLogger.LogInfo($"PlayBranchSequence: archive not found ('{archive}').");
            return;
        }

        var itemsSnapshot = BranchSequenceItems.Select(r => r.Token).ToList();
        var transitionMode = ParseSelectedTransitionMode();
        string branchLabel = SelectedBranch?.Label ?? "Custom";
        var ct = BeginPlayLoad();
        StatusText = $"Loading branch: {branchLabel}…";
        try
        {
            var (seq, segCount, rowIndices) = await Task.Run(() =>
            {
                var byId = _scoreCache.Pieces.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
                var byName = new Dictionary<string, ScorePiece>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in _scoreCache.Pieces)
                {
                    if (!string.IsNullOrWhiteSpace(p.Name)) byName.TryAdd(p.Name, p);
                    if (!string.IsNullOrWhiteSpace(p.Title)) byName.TryAdd(p.Title, p);
                }

                var segments = new List<BranchSegment>();
                var indices = new List<int>();
                for (int rowIdx = 0; rowIdx < itemsSnapshot.Count; rowIdx++)
                {
                    string token = itemsSnapshot[rowIdx];
                    ct.ThrowIfCancellationRequested();
                    if (token == MissionMixEngine.SilenceToken)
                    {
                        segments.Add(new BranchSegment("Pause", TimeSpan.FromSeconds(2.0)));
                        indices.Add(rowIdx);
                        continue;
                    }

                    if (!byId.TryGetValue(token, out var piece) && !byName.TryGetValue(token, out piece))
                    {
                        continue;
                    }

                    if (piece.Parts.Count == 0 && piece.Stems.Count == 0) continue;
                    int bpb = piece.Parts.FirstOrDefault()?.BeatsPerBar ?? 4;
                    segments.Add(new BranchSegment(
                        piece.Title,
                        CreateScorePieceProvider(archive, piece, cancellationToken: ct),
                        ownsProvider: true,
                        bpm: piece.Bpm,
                        beatsPerBar: bpb));
                    indices.Add(rowIdx);
                }

                return (segments.Count > 0 ? new SequentialBranchDataProvider(segments, transitionMode) : null, segments.Count, indices);
            }, ct);

            if (seq is null)
            {
                StatusText = "No playable segments resolved for this branch.";
                CrashLogger.LogInfo("PlayBranchSequence: 0 playable segments.");
                return;
            }

            if (ct.IsCancellationRequested)
            {
                seq.Dispose();
                return;
            }

            ActiveStems.Clear();
            _activeBranchProvider = seq;
            _activeBranchRowIndices = rowIndices;
            _activeBranchLabel = branchLabel;
            _audioHost.Play(seq, 0.0, ownsProvider: true);
            _activePlayingKey = $"branch:{branchLabel}:{segCount}";
            SeekMaximum = Math.Max(1.0, _audioHost.DurationSeconds);
            UpdateActiveBranchHighlight();
            IsPlaying = true;
            StatusText = $"Playing {NowPlayingText}";
            CrashLogger.LogInfo($"Started branch playback: {NowPlayingText} ({StreamRowItem.FormatClock(_audioHost.DurationSeconds)})");
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("PlayBranchSequence", ex);
            StatusText = $"Branch playback error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClearAllNames()
    {
        _nameStore.Tracks.Clear();
        _nameStore.Save();
        ApplyNamesToLoadedStreams();
        StatusText = "Cleared saved track names.";
        CrashLogger.LogInfo(StatusText);
    }

    public void ExportStreamNameTemplate(string outputCsvPath)
    {
        _nameStore.WriteTemplate(
            outputCsvPath,
            FilteredStreams.Select(s => (s.StreamId, Path.GetFileName(s.ContainerPath), s.GroupLabel)));
        StatusText = $"Exported {FilteredStreams.Count:N0} stream names to {outputCsvPath}.";
        CrashLogger.LogInfo(StatusText);
    }

    [RelayCommand]
    private async Task ExtractAllFilteredStreamsAsync()
    {
        if (IsBusy) return;

        // Context-aware: on Score tab, extract all filtered Score pieces ("Save all shown")
        if (SelectedTabIndex == 1)
        {
            await ExtractAllFilteredScorePiecesAsync();
            return;
        }

        if (FilteredStreams.Count == 0)
        {
            StatusText = "No streams loaded to extract.";
            return;
        }
        await ExtractStreamBatchAsync(FilteredStreams.ToList(), ParseSelectedFormat());
    }

    public async Task ExtractSelectedAsync(ExportFormat? overrideFormat = null)
    {
        if (IsBusy) return;

        // Python awc_tool: the chosen format applies to every extractable target.
        var fmt = overrideFormat ?? ParseSelectedFormat();

        // If on Interactive Score tab (or no stream/group selected) and a ScorePiece is selected, export the ScorePiece
        if ((SelectedTabIndex == 1 || (SelectedStream is null && SelectedStreamNode is not StreamGroupNode)) && SelectedScorePiece is not null)
        {
            await ExtractSelectedScorePieceAsync(SelectedScorePiece, fmt);
            return;
        }

        // If a whole Station/Group node is selected in Streams tab, extract all tracks in that group!
        if (SelectedStreamNode is StreamGroupNode grp && grp.Children.Count > 0)
        {
            await ExtractStreamBatchAsync(grp.Children.ToList(), fmt);
            return;
        }

        if (SelectedStream is null)
        {
            StatusText = "Select a stream, station group, or score piece to extract.";
            CrashLogger.LogInfo("ExtractSelectedAsync: nothing selected.");
            return;
        }

        await ExtractStreamBatchAsync([SelectedStream], fmt);
    }

    private async Task ExtractStreamBatchAsync(IReadOnlyList<StreamRowItem> batch, ExportFormat fmt)
    {
        BeginWork($"Extracting {batch.Count:N0} stream(s)…");
        var ct = _workCts!.Token;
        try
        {
            Directory.CreateDirectory(OutputFolder);
            string ext = fmt switch
            {
                ExportFormat.Wav => ".wav",
                ExportFormat.Flac => ".flac",
                ExportFormat.Mp3 => ".mp3",
                _ => ".opus",
            };

            int done = 0;
            var playlistsByDir = new Dictionary<string, List<(string FileName, double Seconds, string Label)>>(StringComparer.OrdinalIgnoreCase);
            var usedInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await Task.Run(async () =>
            {
                foreach (var stream in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    string subDir = batch.Count > 1 && !string.IsNullOrWhiteSpace(stream.GroupLabel)
                        ? Path.Combine(OutputFolder, SanitizeFileName(stream.GroupLabel))
                        : OutputFolder;
                    if (batch.Count > 1)
                    {
                        string categoryDir = !string.IsNullOrWhiteSpace(stream.ExportSubfolder)
                            ? stream.ExportSubfolder
                            : (!stream.HasKnownName ? "Unnamed" : string.Empty);
                        if (!string.IsNullOrWhiteSpace(categoryDir))
                        {
                            subDir = Path.Combine(subDir, SanitizeFileName(categoryDir));
                        }
                    }
                    Directory.CreateDirectory(subDir);

                    string safe = SanitizeFileName(string.IsNullOrWhiteSpace(stream.Artist)
                        ? stream.Title
                        : $"{stream.Artist} - {stream.Title}");
                    string dst = fmt == ExportFormat.AudacityLof
                        ? Path.Combine(subDir, safe, safe + ".lof")
                        : Path.Combine(subDir, safe + ext);

                    // Overwrite existing files on disk; only disambiguate if two distinct streams
                    // in the same batch collide on the exact same target path.
                    if (fmt != ExportFormat.AudacityLof && !usedInBatch.Add(dst))
                    {
                        dst = Path.Combine(subDir, $"{safe}_{stream.StreamIdHex}{ext}");
                        usedInBatch.Add(dst);
                    }

                    long? len = stream.Length > 0 ? stream.Length : null;
                    bool isBank = string.Equals(stream.Kind, "bank", StringComparison.Ordinal);
                    AwcFile? awc = isBank ? null : new AwcFile(stream.ContainerPath, stream.BaseOffset, len);
                    AwcBankFile? bank = isBank ? new AwcBankFile(stream.ContainerPath, stream.BaseOffset, len) : null;

                    // Python awc_tool._extract_worker: rec = self.names.get(s.id), or {"title": label} for a
                    // station-view row label; names.make_tags(rec, station or self._station(ref, s),
                    // len(entries)) — TRACKNUMBER is the running playlist entry count per folder,
                    // and every stream (named or not) gets a playlist entry.
                    if (!playlistsByDir.TryGetValue(subDir, out var m3uEntries))
                    {
                        m3uEntries = [];
                        playlistsByDir[subDir] = m3uEntries;
                    }
                    var rec = _nameStore.Get(stream.StreamId);
                    bool inRpfGroup = stream.ContainerPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)
                                      && stream.PhysicalGroup != 0;
                    string station = !string.IsNullOrEmpty(rec?.Station) ? rec.Station
                        : !string.IsNullOrWhiteSpace(stream.StationLabel) && stream.StationLabel != "Unassigned"
                            ? stream.StationLabel
                            : inRpfGroup ? GroupStationFallback(stream) : string.Empty;
                    if (rec is null)
                    {
                        rec = new TrackRecord { Title = stream.Title, Artist = stream.Artist };
                    }
                    else if (string.IsNullOrWhiteSpace(rec.Title))
                    {
                        rec = new TrackRecord { Title = stream.Title, Artist = rec.Artist, Station = rec.Station };
                    }
                    m3uEntries.Add((Path.GetFileName(dst), stream.DurationSeconds, rec.Label));
                    Dictionary<string, string> tags = NameStore.MakeTags(rec, station, m3uEntries.Count);
                    AwcStream? awcSt = awc is not null && stream.StreamIndex < awc.Streams.Count
                        ? awc.Streams[stream.StreamIndex]
                        : bank is not null && stream.StreamIndex < bank.Streams.Count
                            ? bank.Streams[stream.StreamIndex]
                            : null;
                    bool isRawPcmBank = bank is not null && awcSt is not null && awcSt.Codec != RageConstants.OpusCodecId;
                    bool headroomAppliedOnExport = !isRawPcmBank;
                    if (awcSt is not null)
                    {
                        var markers = awc?.Markers ?? bank?.Markers;
                        string? category = !string.IsNullOrWhiteSpace(stream.ExportSubfolder)
                            ? stream.ExportSubfolder
                            : (!stream.HasKnownName ? "Unnamed" : null);
                        var extraTags = AwcExportMetadata.BuildTags(
                            title: null, artist: null, album: null, trackNumber: null,
                            stream: awcSt,
                            markers: markers,
                            loopTags: true,
                            replayGain: false,
                            awcTags: true,
                            headroomApplied: headroomAppliedOnExport,
                            category: category);
                        foreach (var (k, v) in extraTags)
                        {
                            tags.TryAdd(k, v);
                        }
                        if (fmt != ExportFormat.Opus)
                        {
                            AwcExportMetadata.ApplyExportReplayGain(tags, awcSt,
                                headroomBakedIntoSamples: headroomAppliedOnExport,
                                filePeak: awc?.FilePeak);
                        }
                    }

                    // Station logo as cover art for FLAC / MP3 / Opus / WAV (ID3v2 APIC).
                    string cover = fmt is ExportFormat.Flac or ExportFormat.Mp3 or ExportFormat.Opus or ExportFormat.Wav
                        && stream.ContainerPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)
                        ? StationLogoCatalog.ResolveIconPath(station, _paths)
                        : string.Empty;

                    if (bank is not null)
                    {
                        await ExportBankStreamAsync(stream, bank, dst, fmt, tags, cover, ct);
                    }
                    else if (fmt == ExportFormat.Opus)
                    {
                        // RFC 7845 full passthrough: container headroom in OpusHead.output_gain,
                        // R128_TRACK_GAIN=0 (no double-gain), and no deprecated REPLAYGAIN_* tags.
                        var opusTags = AwcExportMetadata.BuildOpusTags(
                            tags,
                            awcSt?.Headroom ?? 0,
                            headroomInHeader: true,
                            coverArtPath: cover);

                        awc!.Extract(new Dictionary<int, string> { [stream.StreamIndex] = dst }, null, ct,
                            tags: opusTags.Count > 0
                                ? new Dictionary<int, IReadOnlyDictionary<string, string>> { [stream.StreamIndex] = opusTags }
                                : null,
                            applyHeadroom: true);
                    }
                    else if (fmt == ExportFormat.Wav)
                    {
                        using var pkt = new MusicOpusPacketSource(awc!, stream.StreamIndex, applyHeadroom: true);
                        using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                        byte[]? cueChunks = BuildWavCueChunks(awc!);
                        byte[]? smplChunk = awcSt is not null
                            ? AwcExportMetadata.BuildSmplChunk(awcSt, awcSt.SampleRate)
                            : null;
                        byte[]? extraChunks = CombineChunks(cueChunks, smplChunk);
                        WavWriter.WriteFloat32(prov, dst, tags, null, ct, extraChunks,
                            coverArtPath: !string.IsNullOrEmpty(cover) ? cover : null);
                    }
                    else if (fmt == ExportFormat.AudacityLof)
                    {
                        string projDir = Path.Combine(subDir, safe);
                        string rawDir = Path.Combine(projDir, "raw");
                        Directory.CreateDirectory(rawDir);
                        var lofLines = new List<string> { "window" };
                        byte[]? cueChunks = BuildWavCueChunks(awc!);
                        for (int si = 0; si < awc!.Streams.Count; si++)
                        {
                            var lofSt = awc.Streams[si];
                            string wavName = $"{si + 1:D2}_Track_{lofSt.Id:X8}.wav";
                            string wavPath = Path.Combine(projDir, wavName);
                            var lofTags = AwcExportMetadata.BuildTags(
                                title: tags.GetValueOrDefault("TITLE"),
                                artist: tags.GetValueOrDefault("ARTIST"),
                                album: tags.GetValueOrDefault("ALBUM"),
                                trackNumber: si + 1,
                                stream: lofSt,
                                markers: awc.Markers,
                                loopTags: true,
                                replayGain: false,
                                awcTags: true,
                                headroomApplied: true,
                                category: !string.IsNullOrWhiteSpace(stream.ExportSubfolder) ? stream.ExportSubfolder : null);
                            AwcExportMetadata.ApplyExportReplayGain(lofTags, lofSt,
                                headroomBakedIntoSamples: true,
                                filePeak: awc.FilePeak);
                            byte[]? smplChunk = AwcExportMetadata.BuildSmplChunk(lofSt, lofSt.SampleRate);
                            using var pkt = new MusicOpusPacketSource(awc, si, applyHeadroom: true);
                            using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                            WavWriter.WriteFloat32(prov, wavPath, lofTags, null, ct, CombineChunks(cueChunks, smplChunk));
                            File.Copy(wavPath, Path.Combine(rawDir, wavName), overwrite: true);
                            lofLines.Add($"file \"{wavName}\" offset 0.000000");
                        }
                        File.WriteAllLines(dst, lofLines, System.Text.Encoding.UTF8);

                        // Beat / track markers become an Audacity label track next to the .lof
                        // (plan section 5: beat markers -> label track in .lof exports).
                        var labels = new List<(double Seconds, string Text)>();
                        foreach (var c in awc.Cues)
                        {
                            labels.Add((c.Seconds, I18n.Tr("cue_track", c.TrackId)));
                        }

                        foreach (var m in awc.Markers)
                        {
                            if (m.Name == "beat")
                            {
                                labels.Add((m.SampleOffset / 48000.0, "beat"));
                            }
                            else if (m.Name is "intro" or "outro" or "dj")
                            {
                                labels.Add((m.SampleOffset / 48000.0, m.Name));
                            }
                        }

                        if (labels.Count > 0)
                        {
                            labels.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));
                            string labelPath = Path.Combine(projDir, $"{safe} labels.txt");
                            File.WriteAllLines(labelPath, labels.Select(l =>
                                $"{l.Seconds.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)}\t{l.Seconds.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)}\t{l.Text}"),
                                System.Text.Encoding.UTF8);
                        }
                    }
                    else
                    {
                        string? ffmpeg = FfmpegLocator.FindFfmpeg()
                            ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
                        string tmpOpus = dst + ".tmp.opus";
                        try
                        {
                            awc!.Extract(new Dictionary<int, string> { [stream.StreamIndex] = tmpOpus }, null, ct,
                                applyHeadroom: true);
                            var meta = AwcExportMetadata.NormalizeForFfmpeg(tags, fmt);
                            var chapters = AwcExportMetadata.BuildChapters(awc.Markers, awc.Cues, awc.Regions,
                                stream.DurationSeconds, id => I18n.Tr("cue_track", id));
                            await FfmpegLocator.ConvertWithFfmpegAsync(ffmpeg, tmpOpus, dst, fmt, meta,
                                coverArtPath: !string.IsNullOrEmpty(cover) ? cover : null,
                                chapters: chapters,
                                cancellationToken: ct);
                        }
                        finally
                        {
                            if (File.Exists(tmpOpus)) File.Delete(tmpOpus);
                        }
                    }

                    if (ExportJsonSidecar && fmt != ExportFormat.AudacityLof)
                    {
                        // The *.awc.json sidecar: every parsed field of the container and stream.
                        string sidecar = dst.EndsWith(".lof", StringComparison.OrdinalIgnoreCase)
                            ? dst
                            : Path.ChangeExtension(dst, ".awc.json");
                        RageExportMetadata.WriteSidecar(sidecar, awc, bank, stream.StreamIndex, tags, Path.GetFileName(dst));
                    }

                    // Python awc_tool._extract_worker/_split_mix: cut the exported mix at its track
                    // markers (stream copy) when "Split station mixes at track markers" is on.
                    if (SplitMixesAtMarkers && stream.Cues.Count > 0 && fmt != ExportFormat.AudacityLof)
                    {
                        string? ffmpegSplit = FfmpegLocator.FindFfmpeg()
                            ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
                        var cues = stream.Cues
                            .Select(c => (c.Seconds, CueLabel(c.LinkStreamId, c.TrackId)))
                            .ToList();
                        await ExportHelpers.SplitMixAtMarkersAsync(ffmpegSplit, dst, cues, ct);
                    }

                    done++;
                    int d = done;
                    Dispatcher.UIThread.Post(() =>
                    {
                        ProgressValue = (double)d / batch.Count;
                        StatusText = $"Extracted {d:N0}/{batch.Count:N0}: {stream.Title}";
                    });
                }

                if (WriteM3u8 && fmt != ExportFormat.AudacityLof)
                {
                    foreach (var (dir, entries) in playlistsByDir)
                    {
                        NameStore.WriteM3u8(dir, entries);
                    }
                }
            }, ct);

            StatusText = batch.Count == 1
                ? $"Saved: {batch[0].Title} to {OutputFolder}"
                : $"Extracted {done:N0} stream(s) to {OutputFolder}.";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ExtractStreamBatchAsync", ex);
            StatusText = $"Extract error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    /// <summary>
    /// WAV <c>cue </c> + <c>LIST</c>/<c>adtl</c> chunks for a music container's markers: the
    /// trackid cues (labelled with the text table's track name when known), intro/outro, the
    /// paired regions and the DJ windows (plan section 5).
    /// </summary>
    private static byte[]? BuildWavCueChunks(AwcFile awc)
    {
        var points = new List<(double Seconds, string Label)>();
        foreach (var cue in awc.Cues)
        {
            points.Add((cue.Seconds, I18n.Tr("cue_track", cue.TrackId)));
        }

        foreach (var marker in awc.Markers)
        {
            switch (marker.Name)
            {
                case "intro":
                case "outro":
                case "dj":
                    points.Add((marker.SampleOffset / 48000.0, marker.Name));
                    break;
                case "beat":
                    break; // beats are shown on the timeline, not as cue points
            }
        }

        int region = 1;
        foreach (var (start, end) in awc.Regions)
        {
            points.Add((start / 48000.0, $"region {region}"));
            points.Add((end / 48000.0, "region end"));
            region++;
        }

        if (points.Count == 0 && awc.TrackId is { } tid)
        {
            points.Add((0.0, I18n.Tr("cue_track", tid)));
        }

        points.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));
        return points.Count == 0 ? null : AwcExportMetadata.BuildCueChunks(points, 48000);
    }

    /// <summary>
    /// Exports one bank stream (plan 3b): Opus packets pass through 1:1, PCM16 / Float32 go to
    /// WAV / FLAC / MP3 losslessly from the raw <c>0x55</c> bytes (no decode, no resample), XMA2
    /// decodes through the cached FFmpeg float pipeline. Missing FFmpeg is reported as the
    /// "needs FFmpeg" state instead of failing the batch.
    /// </summary>
    private static byte[]? CombineChunks(byte[]? a, byte[]? b)
    {
        if (a is null or { Length: 0 }) return b;
        if (b is null or { Length: 0 }) return a;
        var combined = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, combined, 0, a.Length);
        Buffer.BlockCopy(b, 0, combined, a.Length, b.Length);
        return combined;
    }

    private async Task ExportBankStreamAsync(
        StreamRowItem stream,
        AwcBankFile bank,
        string dst,
        ExportFormat fmt,
        IReadOnlyDictionary<string, string> tags,
        string cover,
        CancellationToken ct)
    {
        if (stream.StreamIndex < 0 || stream.StreamIndex >= bank.Streams.Count)
        {
            throw new AwcError("Bank stream index out of range.");
        }

        var st = bank.Streams[stream.StreamIndex];
        var (dataOff, dataSize) = bank.Data[stream.StreamIndex];
        var support = AwcCodecs.Support(st.AudioCodec, FfmpegLocator.FindFfmpeg());
        if (support == AwcCodecSupport.NeedsFfmpeg)
        {
            throw new AwcError($"{st.CodecName} needs FFmpeg — ffmpeg was not found in the app folder or PATH.");
        }

        if (support == AwcCodecSupport.Unsupported)
        {
            throw new AwcError($"Unsupported codec: {st.CodecName}");
        }

        if (fmt == ExportFormat.Opus && st.Codec == RageConstants.OpusCodecId)
        {
            // Bit-exact passthrough of the bank's Opus packets with RFC 7845 headroom + tags.
            long frames = st.OpusChannels > 0 ? st.HeaderSamples / (uint)st.OpusChannels : st.HeaderSamples;
            var pkt = new RawBankOpusPacketSource(stream.ContainerPath, dataOff, dataSize,
                st.OpusChannels, st.Headroom, applyHeadroom: true, frameBudget: frames);
            var opusTags = AwcExportMetadata.BuildOpusTags(
                tags,
                st.Headroom,
                headroomInHeader: true,
                coverArtPath: cover);

            pkt.WriteOggOpus(dst, opusTags);
            return;
        }

        string? exactWav = null;
        try
        {
            if (st.Codec == RageConstants.OpusCodecId)
            {
                long frames = st.OpusChannels > 0 ? st.HeaderSamples / (uint)st.OpusChannels : st.HeaderSamples;
                using var pkt = new RawBankOpusPacketSource(stream.ContainerPath, dataOff, dataSize,
                    st.OpusChannels, st.Headroom, applyHeadroom: true, frameBudget: frames);
                byte[]? smpl = AwcExportMetadata.BuildSmplChunk(st, st.SampleRate);
                byte[]? cues = BuildBankCueChunks(bank);
                if (fmt == ExportFormat.Wav)
                {
                    using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                    WavWriter.WriteFloat32(prov, dst, tags, null, ct, CombineChunks(cues, smpl),
                        coverArtPath: !string.IsNullOrEmpty(cover) ? cover : null);
                    return;
                }

                // FLAC / MP3: write Ogg Opus to a temp .opus file so FFmpeg detects the container properly.
                exactWav = Path.Combine(Path.GetTempPath(), $"awc_bank_{Guid.NewGuid():N}.opus");
                pkt.WriteOggOpus(exactWav);
            }
            else
            {
                var raw = ReadChunkBytes(stream.ContainerPath, dataOff, dataSize);
                PcmSampleFormat pcmFormat;
                if (st.Codec is 0x00 or 0x02)
                {
                    pcmFormat = st.Codec == 0x00 ? PcmSampleFormat.S16Le : PcmSampleFormat.F32Le;
                }
                else
                {
                    // XMA2: decode once through FFmpeg and cache the float samples.
                    string? cached = Xma2Decoder.DecodeToCachedFloat(stream.ContainerPath, dataOff, dataSize,
                        st.OpusChannels, st.SampleRate, st.HeaderSamples, raw);
                    raw = cached is null
                        ? throw new AwcError($"{st.CodecName} needs FFmpeg — ffmpeg was not found in the app folder or PATH.")
                        : await File.ReadAllBytesAsync(cached, ct);
                    pcmFormat = PcmSampleFormat.F32Le;
                }

                byte[]? smpl = AwcExportMetadata.BuildSmplChunk(st, st.SampleRate);
                if (fmt == ExportFormat.Wav)
                {
                    AwcPcmExporter.WriteLosslessWav(dst, raw, pcmFormat, st.OpusChannels, st.SampleRate, tags,
                        cueChunks: BuildBankCueChunks(bank),
                        smplChunk: smpl,
                        coverArtPath: !string.IsNullOrEmpty(cover) ? cover : null);
                    return;
                }

                // FLAC / MP3 / Opus: convert from the exact WAV so nothing is lost on the way in.
                exactWav = Path.Combine(Path.GetTempPath(), $"awc_bank_{Guid.NewGuid():N}.wav");
                AwcPcmExporter.WriteLosslessWav(exactWav, raw, pcmFormat, st.OpusChannels, st.SampleRate, null,
                    cueChunks: null, smplChunk: smpl);
            }

            if (fmt == ExportFormat.Opus)
            {
                // Encode the exact WAV to Opus (FFmpeg's libopus); the passthrough path above is
                // for streams that are already Opus. RFC 7845: strip REPLAYGAIN_*, set R128_TRACK_GAIN.
                string? ffmpegEnc = FfmpegLocator.FindFfmpeg()
                    ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
                var encArgs = new List<string> { "-y", "-v", "error", "-i", exactWav!, "-c:a", "libopus", "-b:a", "192k" };
                var encMeta = AwcExportMetadata.NormalizeForFfmpeg(tags, ExportFormat.Opus);
                if (st.Headroom != 0)
                {
                    encMeta["R128_TRACK_GAIN"] = OggOpusWriter.HeadroomToOpusGain(st.Headroom).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                if (!string.IsNullOrEmpty(cover))
                {
                    string? pic = AwcExportMetadata.BuildOpusPictureTag(cover);
                    if (pic is not null) encMeta["METADATA_BLOCK_PICTURE"] = pic;
                }
                foreach (var (k, v) in encMeta)
                {
                    if (string.IsNullOrWhiteSpace(v)) continue;
                    encArgs.Add("-metadata");
                    encArgs.Add($"{k}={v}");
                }

                encArgs.Add(dst);
                await FfmpegLocator.RunFfmpegAsync(ffmpegEnc, encArgs, ct);
                return;
            }

            string? ffmpeg = FfmpegLocator.FindFfmpeg()
                ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
            var meta = AwcExportMetadata.NormalizeForFfmpeg(tags, fmt);
            var chapters = AwcExportMetadata.BuildChapters(bank.Markers, [], bank.Regions, st.EstimatedSeconds, id => I18n.Tr("cue_track", id));
            await FfmpegLocator.ConvertWithFfmpegAsync(ffmpeg, exactWav!, dst, fmt, meta,
                coverArtPath: !string.IsNullOrEmpty(cover) ? cover : null,
                chapters: chapters,
                cancellationToken: ct);
        }
        finally
        {
            if (exactWav is not null)
            {
                try { if (File.Exists(exactWav)) File.Delete(exactWav); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>WAV cue chunks for a bank container's intro/outro/region/dj markers.</summary>
    private static byte[]? BuildBankCueChunks(AwcBankFile bank)
    {
        var points = new List<(double Seconds, string Label)>();
        foreach (var m in bank.Markers)
        {
            if (m.Name is "intro" or "outro" or "dj")
            {
                points.Add((m.SampleOffset / 48000.0, m.Name));
            }
        }

        foreach (var (start, end) in bank.Regions)
        {
            points.Add((start / 48000.0, "region start"));
            points.Add((end / 48000.0, "region end"));
        }

        points.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));
        return points.Count == 0 ? null : AwcExportMetadata.BuildCueChunks(points, 48000);
    }

    private async Task ExtractSelectedScorePieceAsync(ScorePiece piece, ExportFormat fmt)
    {
        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Audio archive (audio.rpf) not found for score extraction.";
            return;
        }

        var uniqueStems = piece.Stems
            .Where(s => s.BaseOffset > 0)
            .GroupBy(s => (s.BaseOffset, s.StreamIndex))
            .Select(g => g.First())
            .ToList();
        if (uniqueStems.Count == 0)
        {
            StatusText = $"Score piece '{piece.Title}' has no extractable stems.";
            return;
        }

        BeginWork($"Extracting score: {piece.Title}…");
        var ct = _workCts!.Token;
        try
        {
            string finalTarget = await ExportScorePieceCoreAsync(archive, piece, uniqueStems, fmt, ct);
            StatusText = uniqueStems.Count > 1 && fmt == ExportFormat.Opus
                ? $"Saved {uniqueStems.Count} stem files to: {OutputFolder}"
                : $"Saved: {finalTarget}";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ExtractSelectedScorePieceAsync", ex);
            StatusText = $"Score extract error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    /// <summary>
    /// Exports one score piece exactly like Python <c>awc_score_ui</c> (folder layout, tags, stems,
    /// Audacity <c>.lof</c>). Shared by the single-piece and the batch export; returns the main target path.
    /// </summary>
    private async Task<string> ExportScorePieceCoreAsync(
        string archive,
        ScorePiece piece,
        List<ScoreStemInfo> uniqueStems,
        ExportFormat fmt,
        CancellationToken ct)
    {
        {
            Directory.CreateDirectory(OutputFolder);
            string ext = fmt switch
            {
                ExportFormat.Wav => ".wav",
                ExportFormat.Flac => ".flac",
                ExportFormat.Mp3 => ".mp3",
                _ => ".opus",
            };

            // Python awc_score_ui: out/<group_name>/<safe sub>/<safe title>[ _stems]/…
            string groupDir = ExportHelpers.SafeFileName(ScoreEngine.GroupName(piece.Group), "_");
            string subDir = ExportHelpers.SafeFileName(piece.Subgroup, "_");
            string titleName = ExportHelpers.SafeFileName(piece.Title, "_");
            string pieceDir = Path.Combine(OutputFolder, groupDir, subDir);
            string stemsDir = Path.Combine(pieceDir, titleName + "_stems");
            string baseName = titleName;

            // Python awc_score_ui batch/single export: {"TITLE": title, "ALBUM": "<group name> – <sub>",
            // "COMMENT": name}.
            var pieceTags = new Dictionary<string, string>
            {
                ["TITLE"] = piece.Title,
                ["ALBUM"] = $"{ScoreEngine.GroupName(piece.Group)} \u2013 {piece.Subgroup}",
                ["COMMENT"] = piece.Name,
            };

            string finalTarget = fmt == ExportFormat.AudacityLof
                ? Path.Combine(pieceDir, titleName, ExportHelpers.SafeStem(string.IsNullOrWhiteSpace(piece.Title) ? piece.Name : piece.Title) + ".lof")
                : Path.Combine(pieceDir, titleName + ext);
            CrashLogger.LogInfo($"Extracting score piece '{piece.Title}' ({uniqueStems.Count} stem(s)) -> {finalTarget} ({fmt})");

            await Task.Run(async () =>
            {
                if (fmt == ExportFormat.AudacityLof)
                {
                    string projDir = Path.Combine(pieceDir, titleName);
                    string rawDir = Path.Combine(projDir, "raw");
                    Directory.CreateDirectory(rawDir);
                    var lofLines = new List<string> { "window" };
                    int idx = 0;
                    foreach (var st in uniqueStems)
                    {
                        ct.ThrowIfCancellationRequested();
                        idx++;
                        string stemLabel = SanitizeFileName(string.IsNullOrWhiteSpace(st.StemName) ? $"Layer_{idx}" : st.StemName);
                        string wavName = $"{idx:D2}_{ExportHelpers.SafeStem(stemLabel)}.wav";
                        string wavPath = Path.Combine(projDir, wavName);
                        using var pkt = CreateScoreStemPacketSource(archive, st);
                        using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                        WavWriter.WriteFloat32(prov, wavPath, null, ct);
                        File.Copy(wavPath, Path.Combine(rawDir, wavName), overwrite: true);
                        lofLines.Add($"file \"{wavName}\" offset 0.000000");
                        Dispatcher.UIThread.Post(() => ProgressValue = (double)idx / uniqueStems.Count);
                    }
                    File.WriteAllLines(finalTarget, lofLines, System.Text.Encoding.UTF8);
                    string durStr = piece.DurationSeconds.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
                    File.WriteAllText(
                        Path.Combine(projDir, "sections_labels.txt"),
                        $"0.000000\t{durStr}\t{piece.Title}\n",
                        System.Text.Encoding.UTF8);
                }
                else if (ScoreStemsOnly)
                {
                    Directory.CreateDirectory(stemsDir);
                    int idx = 0;
                    foreach (var st in uniqueStems)
                    {
                        ct.ThrowIfCancellationRequested();
                        idx++;
                        string stemLabel = SanitizeFileName(string.IsNullOrWhiteSpace(st.StemName) ? $"Stem_{idx}" : st.StemName);
                        string outPath = uniqueStems.Count == 1 && !ScoreStemsOnly
                            ? finalTarget
                            : Path.Combine(stemsDir, $"{idx:D2}_{ExportHelpers.SafeFileName(stemLabel, "STEM")}{ext}");
                        if (fmt == ExportFormat.Opus)
                        {
                            // Python awc_score.export_stems: stags = piece tags with TITLE overridden.
                            var stTags = new Dictionary<string, string>(pieceTags)
                            {
                                ["TITLE"] = $"{piece.Title} \u2013 {(string.IsNullOrWhiteSpace(st.StemName) ? $"Layer {idx}" : st.StemName)}",
                            };
                            if (st.IsRawBankStream)
                            {
                                using var raw = new RawBankOpusPacketSource(archive, st.BaseOffset, st.Length, st.Channels, st.Headroom, applyHeadroom: true);
                                raw.WriteOggOpus(outPath, stTags);
                            }
                            else
                            {
                                var awc = new AwcFile(archive, st.BaseOffset, st.Length > 0 ? st.Length : null);
                                awc.Extract(new Dictionary<int, string> { [st.StreamIndex] = outPath }, null, ct,
                                    tags: new Dictionary<int, IReadOnlyDictionary<string, string>> { [st.StreamIndex] = stTags });
                            }
                        }
                        else if (fmt == ExportFormat.Wav)
                        {
                            var stTags = new Dictionary<string, string>(pieceTags)
                            {
                                ["TITLE"] = $"{piece.Title} \u2013 {(string.IsNullOrWhiteSpace(st.StemName) ? $"Layer {idx}" : st.StemName)}",
                            };
                            using var pkt = CreateScoreStemPacketSource(archive, st);
                            using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                            WavWriter.WriteFloat32(prov, outPath, stTags, null, ct);
                        }
                        else
                        {
                            string? ffmpeg = FfmpegLocator.FindFfmpeg()
                                ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
                            string tmpWav = outPath + ".tmp.wav";
                            try
                            {
                                var stTags = new Dictionary<string, string>(pieceTags)
                                {
                                    ["TITLE"] = $"{piece.Title} \u2013 {(string.IsNullOrWhiteSpace(st.StemName) ? $"Layer {idx}" : st.StemName)}",
                                };
                                using var pkt = CreateScoreStemPacketSource(archive, st);
                                using var prov = new AwcOpusDataProvider(pkt, ownsSource: false);
                                WavWriter.WriteFloat32(prov, tmpWav, null, ct);
                                await FfmpegLocator.ConvertWithFfmpegAsync(ffmpeg, tmpWav, outPath, fmt,
                                    stTags.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value),
                                    cancellationToken: ct);
                            }
                            finally
                            {
                                if (File.Exists(tmpWav)) File.Delete(tmpWav);
                            }
                        }
                        Dispatcher.UIThread.Post(() => ProgressValue = (double)idx / uniqueStems.Count);
                    }
                }
                else
                {
                    using var mixer = CreateScorePieceProvider(archive, piece);
                    if (fmt == ExportFormat.Wav)
                    {
                        WavWriter.WriteFloat32(mixer, finalTarget, pieceTags, p => Dispatcher.UIThread.Post(() => ProgressValue = p), ct);
                    }
                    else
                    {
                        string? ffmpeg = FfmpegLocator.FindFfmpeg()
                            ?? throw new InvalidOperationException("ffmpeg not found in app folder or PATH.");
                        string tmpWav = finalTarget + ".tmp.wav";
                        try
                        {
                            WavWriter.WriteFloat32(mixer, tmpWav, p => Dispatcher.UIThread.Post(() => ProgressValue = p * 0.7), ct);
                            await FfmpegLocator.ConvertWithFfmpegAsync(ffmpeg, tmpWav, finalTarget, fmt,
                                pieceTags.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value),
                                cancellationToken: ct);
                        }
                        finally
                        {
                            if (File.Exists(tmpWav)) File.Delete(tmpWav);
                        }
                    }
                }
            }, ct);

            return finalTarget;
        }
    }

    [RelayCommand]
    private async Task ScanMissionScriptsAsync()
    {
        if (string.IsNullOrWhiteSpace(ScriptsFolder) || !Directory.Exists(ScriptsFolder) || IsBusy)
        {
            StatusText = "Choose a valid scripts folder first.";
            return;
        }

        BeginWork("Scanning mission scripts…");
        CrashLogger.LogInfo($"Scanning mission scripts: '{ScriptsFolder}' (extra names: '{ExtraNamesPath}')");
        try
        {
            _settings.LastScriptsDir = ScriptsFolder;
            _settings.LastNamesPath = ExtraNamesPath;
            SaveSettings();

            int lastLoggedPct = -10;
            var res = await Task.Run(() => MissionMixEngine.ScanScriptFolder(
                ScriptsFolder,
                _scoreCache.Pieces,
                string.IsNullOrWhiteSpace(ExtraNamesPath) ? null : ExtraNamesPath,
                (f, msg) =>
                {
                    int pct = (int)(f * 100);
                    if (pct >= lastLoggedPct + 10 || f < 0.09)
                    {
                        lastLoggedPct = pct;
                        CrashLogger.LogVerbose($"[MissionScan] {pct}% {msg}");
                    }
                    Dispatcher.UIThread.Post(() => { ProgressValue = f; StatusText = msg; });
                },
                _workCts!.Token));

            _missionCache = res;
            MissionMixEngine.SaveCache(res, _paths);
            RefreshMissionList();
            StatusText = $"Found {res.Missions.Count} scripts ({res.MatchedCount} matched, {res.SubgroupCount} linked).";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
            CrashLogger.LogInfo("Mission script scan cancelled.");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ScanMissionScriptsAsync", ex);
            StatusText = $"Script scan error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    [RelayCommand]
    private void MoveSequenceUp()
    {
        int i = SelectedSequenceIndex;
        if (i <= 0 || i >= BranchSequenceItems.Count) return;
        (BranchSequenceItems[i - 1], BranchSequenceItems[i]) = (BranchSequenceItems[i], BranchSequenceItems[i - 1]);
        SelectedSequenceIndex = i - 1;
    }

    [RelayCommand]
    private void MoveSequenceDown()
    {
        int i = SelectedSequenceIndex;
        if (i < 0 || i >= BranchSequenceItems.Count - 1) return;
        (BranchSequenceItems[i + 1], BranchSequenceItems[i]) = (BranchSequenceItems[i], BranchSequenceItems[i + 1]);
        SelectedSequenceIndex = i + 1;
    }

    [RelayCommand]
    private void AddSilencePause()
    {
        int insertAt = SelectedSequenceIndex >= 0 ? SelectedSequenceIndex + 1 : BranchSequenceItems.Count;
        BranchSequenceItems.Insert(insertAt, new BranchSequenceRow(MissionMixEngine.SilenceToken));
        RecalculateBranchDuration();
    }

    [RelayCommand]
    private void RemoveSequenceItem()
    {
        int i = SelectedSequenceIndex;
        if (i < 0 || i >= BranchSequenceItems.Count) return;
        BranchSequenceItems.RemoveAt(i);
        RecalculateBranchDuration();
    }

    [RelayCommand]
    private async Task ScanRpfArchiveAsync()
    {
        if (string.IsNullOrWhiteSpace(RpfArchivePath) || !File.Exists(RpfArchivePath) || IsBusy)
        {
            StatusText = "Choose an RPF9 archive first.";
            return;
        }

        BeginWork("Reading RPF9 archive contents…");
        try
        {
            bool useCache = UseScanCache;
            var (scan, fromCache) = await Task.Run(() => Rpf9Scanner.CachedScan(
                RpfArchivePath,
                p => Dispatcher.UIThread.Post(() => ProgressValue = p),
                _workCts!.Token,
                useCache));

            _lastRpfIndex = scan;
            var fileEntries = scan.Entries.Where(e => !e.Kind.Equals("rpf", StringComparison.OrdinalIgnoreCase)).ToList();
            var typeCounts = fileEntries
                .GroupBy(e => Rpf9Scanner.FileType(e), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ToList();
            RpfTypeOptions.Clear();
            RpfTypeOptions.Add($"All types ({fileEntries.Count:N0})");
            foreach (var g in typeCounts)
            {
                RpfTypeOptions.Add($"{g.Key} ({g.Count():N0})");
            }
            SelectedRpfType = RpfTypeOptions[0];
            RefreshFilteredRpfEntries();
            string mode = scan.Mode == "toc"
                ? $"decrypted table of contents{(scan.Platform is null ? "" : $", {scan.Platform}")}"
                : "raw scan";
            StatusText = $"Found {fileEntries.Count:N0} extractable entries in {Path.GetFileName(RpfArchivePath)} ({mode}{(fromCache ? ", cached" : "")}).";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ScanRpfArchiveAsync", ex);
            StatusText = $"RPF9 scan error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    [RelayCommand]
    private async Task ExtractSelectedRpfEntryAsync()
    {
        if (SelectedRpfEntry is null || string.IsNullOrWhiteSpace(RpfArchivePath) || !File.Exists(RpfArchivePath) || IsBusy)
        {
            StatusText = "Select an RPF9 entry first.";
            return;
        }
        await ExtractRpfEntriesAsync([SelectedRpfEntry]);
    }

    [RelayCommand]
    private async Task ExtractAllRpfEntriesAsync()
    {
        if (RpfEntries.Count == 0 || string.IsNullOrWhiteSpace(RpfArchivePath) || !File.Exists(RpfArchivePath) || IsBusy)
        {
            StatusText = "Read an RPF9 archive first.";
            return;
        }
        await ExtractRpfEntriesAsync(RpfEntries.ToList());
    }

    private void RefreshFilteredRpfEntries()
    {
        RpfEntries.Clear();
        if (_lastRpfIndex is null)
        {
            RpfSummaryText = string.Empty;
            return;
        }
        string? wantedType = null;
        if (!string.IsNullOrWhiteSpace(SelectedRpfType) && !SelectedRpfType.StartsWith("All types", StringComparison.OrdinalIgnoreCase))
        {
            int sp = SelectedRpfType.IndexOf(' ');
            wantedType = sp > 0 ? SelectedRpfType[..sp] : SelectedRpfType;
        }
        long totalBytes = 0;
        foreach (var e in _lastRpfIndex.Entries)
        {
            if (e.Kind.Equals("rpf", StringComparison.OrdinalIgnoreCase)) continue;
            if (wantedType is not null && !Rpf9Scanner.FileType(e).Equals(wantedType, StringComparison.OrdinalIgnoreCase)) continue;
            RpfEntries.Add(e);
            totalBytes += e.Size;
        }
        string mode = _lastRpfIndex.Mode == "toc"
            ? $"TOC{(_lastRpfIndex.Platform is null ? "" : $" ({_lastRpfIndex.Platform})")}"
            : "raw scan";
        RpfSummaryText = $"{RpfEntries.Count:N0} files, {totalBytes / (1024.0 * 1024.0):F1} MiB · {mode}";
    }

    private async Task ExtractAllFilteredScorePiecesAsync()
    {
        if (FilteredScorePieces.Count == 0)
        {
            StatusText = "No score pieces to extract.";
            return;
        }
        string archive = ResolveScoreArchive();
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            StatusText = "Audio archive (audio.rpf) not found for score extraction.";
            return;
        }

        var fmt = ParseSelectedFormat();
        var pieces = FilteredScorePieces.ToList();
        BeginWork($"Extracting {pieces.Count:N0} score piece(s)…");
        var ct = _workCts!.Token;
        try
        {
            string ext = fmt switch { ExportFormat.Wav => ".wav", ExportFormat.Flac => ".flac", ExportFormat.Mp3 => ".mp3", _ => ".opus" };
            int written = 0, skipped = 0;
            for (int i = 0; i < pieces.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var p = pieces[i];
                var stems = p.Stems
                    .Where(s => s.BaseOffset > 0)
                    .GroupBy(s => (s.BaseOffset, s.StreamIndex))
                    .Select(g => g.First())
                    .ToList();
                // Same Python layout as the single export: <group name>/<sub>/<title><ext>; keep existing files.
                string existing = Path.Combine(OutputFolder,
                    ExportHelpers.SafeFileName(ScoreEngine.GroupName(p.Group), "_"),
                    ExportHelpers.SafeFileName(p.Subgroup, "_"),
                    ExportHelpers.SafeFileName(p.Title, "_") + ext);
                if (stems.Count == 0 || (!ScoreStemsOnly && fmt != ExportFormat.AudacityLof && File.Exists(existing)))
                {
                    skipped++;
                }
                else
                {
                    await ExportScorePieceCoreAsync(archive, p, stems, fmt, ct);
                    written++;
                }
                ProgressValue = (i + 1) / (double)pieces.Count;
                StatusText = $"Score export: {i + 1}/{pieces.Count} ({written} written, {skipped} kept)…";
            }
            StatusText = $"Score export complete: {written} written, {skipped} already existed.";
        }
        catch (OperationCanceledException) { StatusText = I18n.Tr("st_cancelled"); }
        catch (Exception ex) { StatusText = $"Score export error: {ex.Message}"; }
        finally { EndWork(); }
    }

    private async Task ExtractRpfEntriesAsync(IReadOnlyList<RpfEntry> entries)
    {
        BeginWork($"Extracting {entries.Count:N0} RPF9 member(s)…");
        var ct = _workCts!.Token;
        try
        {
            string outDir = Path.Combine(OutputFolder, "RPF", SanitizeFileName(Path.GetFileNameWithoutExtension(RpfArchivePath)));
            Directory.CreateDirectory(outDir);
            int done = 0, skipped = 0, failed = 0;
            await Task.Run(() =>
            {
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string memberName = _lastRpfIndex is not null
                        ? Rpf9Scanner.MemberName(_lastRpfIndex, entry)
                        : $"member_{entry.Offset:X}.{Rpf9Scanner.FileType(entry)}";
                    string dst = Path.Combine(outDir, memberName);
                    if (File.Exists(dst))
                    {
                        skipped++;
                    }
                    else
                    {
                        try
                        {
                            Rpf9Scanner.ExtractMember(RpfArchivePath, entry, dst, ct);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch
                        {
                            failed++;
                        }
                    }
                    done++;
                    if (done % 5 == 0 || done == entries.Count)
                    {
                        int d = done;
                        Dispatcher.UIThread.Post(() =>
                        {
                            ProgressValue = (double)d / entries.Count;
                            StatusText = $"Extracted {d:N0}/{entries.Count:N0} RPF9 members…";
                        });
                    }
                }
            }, ct);
            StatusText = $"RPF9 extract done: {done - skipped - failed:N0} written, {skipped:N0} kept, {failed:N0} failed → {outDir}";
            CrashLogger.LogInfo(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = I18n.Tr("st_cancelled");
        }
        catch (Exception ex)
        {
            CrashLogger.LogError("ExtractRpfEntriesAsync", ex);
            StatusText = $"RPF9 extract error: {ex.Message}";
        }
        finally
        {
            EndWork();
        }
    }

    public void ExportScoreNamesCsv(string outputPath)
    {
        ScoreEngine.ExportNamesCsv(FilteredScorePieces, Path.GetFileName(ScoreArchivePath), _nameStore, outputPath);
        StatusText = $"Exported {FilteredScorePieces.Count} score names to {outputPath}.";
    }

    public void ExportMissionMarkdown(string outputPath)
    {
        if (_missionCache is null)
        {
            StatusText = "No mission scan loaded yet.";
            return;
        }
        MissionMixEngine.ExportMarkdown(_missionCache, outputPath);
        StatusText = $"Exported Markdown report to {outputPath}.";
    }

    private void LoadCachedScoreAndMissions()
    {
        _scoreCache = ScoreEngine.LoadCache(_paths);
        if (!string.IsNullOrWhiteSpace(_scoreCache.ArchivePath) && string.IsNullOrWhiteSpace(ScoreArchivePath))
        {
            ScoreArchivePath = _scoreCache.ArchivePath;
        }
        _missionCache = MissionMixEngine.LoadCache(_paths);
        RefreshFilteredScore();
        RefreshMissionList();
        CrashLogger.LogInfo($"Loaded score cache (schema v{_scoreCache.SchemaVersion}, catalog v{ScoreCatalogBuilder.Version}, {_scoreCache.Music.Scores.Count} music scores): {_scoreCache.Pieces.Count} total pieces ({FilteredScorePieces.Count} visible at >= {ScoreMinSeconds}s)");
    }

    private void RefreshFilteredStreams()
    {
        FilteredStreams.Clear();
        StreamTreeNodes.Clear();

        var matches = new List<StreamRowItem>();
        foreach (var s in _allStreams)
        {
            if (s.DurationSeconds < MinDurationSeconds) continue;
            if (!string.IsNullOrWhiteSpace(StreamSearch)
                && !s.Title.Contains(StreamSearch, StringComparison.OrdinalIgnoreCase)
                && !s.Artist.Contains(StreamSearch, StringComparison.OrdinalIgnoreCase)
                && !s.GroupLabel.Contains(StreamSearch, StringComparison.OrdinalIgnoreCase)
                && !s.ContainerName.Contains(StreamSearch, StringComparison.OrdinalIgnoreCase)
                && !s.StreamIdHex.Contains(StreamSearch, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Codec filter (plan section 6): music only by default (the speech/score/SFX banks are
            // hundreds of thousands of streams), then Opus / PCM16 / Float32 / XMA2, or the bank kind.
            switch (SelectedCodecFilter)
            {
                case "Music" when string.Equals(s.Kind, "bank", StringComparison.Ordinal):
                case "Banks" when !string.Equals(s.Kind, "bank", StringComparison.Ordinal):
                case "Opus" when !s.Codec.Equals("Opus", StringComparison.Ordinal):
                case "PCM16" when !s.Codec.Equals("PCM", StringComparison.OrdinalIgnoreCase) && !s.Codec.Equals("PCM16", StringComparison.OrdinalIgnoreCase):
                case "Float32" when !s.Codec.Equals("Float32", StringComparison.OrdinalIgnoreCase):
                case "XMA2" when !s.Codec.Equals("XMA2", StringComparison.OrdinalIgnoreCase):
                    continue;
            }

            matches.Add(s);
        }

        bool autoExpand = !string.IsNullOrWhiteSpace(StreamSearch);

        if (GroupByContainer)
        {
            var grouped = matches
                .GroupBy(s => (s.ContainerPath, s.BaseOffset))
                .OrderBy(g => g.Key.ContainerPath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Key.BaseOffset);

            foreach (var g in grouped)
            {
                var ordered = g.OrderBy(s => s.StreamIndex).ToList();
                var first = ordered[0];
                string cname = string.IsNullOrWhiteSpace(first.ContainerName)
                    ? $"{Path.GetFileNameWithoutExtension(first.ContainerPath)}_at_{first.BaseOffset:X16}"
                    : first.ContainerName;
                double maxDur = ordered.Max(s => s.DurationSeconds);
                string label = $"{cname} — {StreamRowItem.FormatClock(maxDur)}";
                foreach (var item in ordered) FilteredStreams.Add(item);
                StreamTreeNodes.Add(new StreamGroupNode(label, ordered, isExpanded: autoExpand));
            }
        }
        else if (GroupByStation)
        {
            static int StationBucket(string label)
            {
                if (string.IsNullOrWhiteSpace(label) || label.Equals("Unassigned", StringComparison.OrdinalIgnoreCase))
                    return 2; // Always last
                if (label.StartsWith("Podcast:", StringComparison.OrdinalIgnoreCase))
                    return 1; // Podcasts after radio stations
                return 0;     // Radio stations A-Z first
            }

            var grouped = matches
                .GroupBy(s => s.GroupLabel, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => StationBucket(g.Key))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var g in grouped)
            {
                var ordered = g
                    .OrderBy(s => string.IsNullOrWhiteSpace(s.Artist) ? 1 : 0)
                    .ThenBy(s => s.Artist, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var item in ordered) FilteredStreams.Add(item);
                StreamTreeNodes.Add(new StreamGroupNode(g.Key, ordered, isExpanded: autoExpand || g.Count() <= 20 && StreamTreeNodes.Count == 0));
            }
        }
        else
        {
            var grouped = matches
                .GroupBy(s => s.PhysicalGroup)
                .OrderBy(g => g.Key);

            foreach (var g in grouped)
            {
                var ordered = g.ToList();
                string label = ordered[0].PositionLabel;
                foreach (var item in ordered) FilteredStreams.Add(item);
                StreamTreeNodes.Add(new StreamGroupNode(label, ordered, isExpanded: autoExpand));
            }
        }
    }

    private void RefreshFilteredScore()
    {
        string? prevCategory = SelectedScoreCategory?.Name;
        FilteredScorePieces.Clear();
        ScoreTreeNodes.Clear();

        static (int Order, string Display) ScoreGroupMeta(string raw) => raw.ToLowerInvariant() switch
        {
            "openworld" or "open_world" => (0, I18n.Tr("score_open_world")),
            "mission" or "missions" => (1, I18n.Tr("score_missions")),
            "compound" or "compounds" => (2, I18n.Tr("score_compounds")),
            "activity" or "activities" => (3, I18n.Tr("score_activities")),
            "places" => (4, I18n.Tr("score_places")),
            "menu" => (5, I18n.Tr("score_menu")),
            _ => (6, string.IsNullOrWhiteSpace(raw) ? "Other" : raw),
        };

        string[] words = string.IsNullOrWhiteSpace(ScoreSearch)
            ? []
            : ScoreSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var matches = new List<(ScorePiece Piece, string Imported)>();
        foreach (var p in _scoreCache.Pieces)
        {
            if (p.DurationSeconds < ScoreMinSeconds) continue;
            string imported = ScoreEngine.ResolveImportedName(p, _nameStore);
            if (words.Length > 0)
            {
                string grpName = ScoreGroupMeta(p.Group).Display;
                string stemText = string.Join(' ', p.Stems.Select(s => $"{s.StreamIdHex} {s.StemName}"));
                string hay = $"{grpName} {p.Subgroup} {p.Title} {p.Name} {stemText} {imported}";
                bool allMatch = true;
                foreach (string w in words)
                {
                    if (!hay.Contains(w, StringComparison.OrdinalIgnoreCase))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (!allMatch) continue;
            }
            matches.Add((p, imported));
            FilteredScorePieces.Add(p);
        }

        // Map subgroup -> best mission script name (matching Python fill())
        var subScript = new Dictionary<string, (int Count, string Name)>(StringComparer.OrdinalIgnoreCase);
        if (_missionCache is not null)
        {
            foreach (var m in _missionCache.Missions)
            {
                if (string.IsNullOrWhiteSpace(m.ScoreSubgroup)) continue;
                int evCount = m.MatchedEvents.Count;
                if (!subScript.TryGetValue(m.ScoreSubgroup, out var cur) || evCount > cur.Count)
                {
                    subScript[m.ScoreSubgroup] = (evCount, string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name);
                }
            }
        }

        bool autoExpand = words.Length > 0;

        // Preserve canonical group order and exact subgroup/piece order from score.json (like Python fill())
        var byGroup = matches
            .GroupBy(x => ScoreGroupMeta(x.Piece.Group))
            .OrderBy(g => g.Key.Order)
            .ThenBy(g => g.Key.Display, StringComparer.OrdinalIgnoreCase);

        foreach (var grp in byGroup)
        {
            var subNodes = new List<object>();
            var bySub = grp.GroupBy(x => string.IsNullOrWhiteSpace(x.Piece.Subgroup) ? "(General)" : x.Piece.Subgroup, StringComparer.OrdinalIgnoreCase);

            foreach (var sg in bySub)
            {
                var subList = sg.ToList();
                var subPieces = subList.Select(x => x.Piece).ToList();
                var rows = subList.Select(x => (object)new ScorePieceTreeRow(x.Piece, x.Imported)).ToList();

                string brTxt = string.Empty;
                string scrTxt = string.Empty;
                if (_missionCache is not null && subPieces.Count >= 2)
                {
                    var brs = MissionMixEngine.BranchesForSubgroup(sg.Key, subPieces, _missionCache);
                    if (brs.Count > 1) brTxt = $"{brs.Count} branches";
                    else if (brs.Count == 1) brTxt = "1 mix";
                    if (subScript.TryGetValue(sg.Key, out var sc)) scrTxt = sc.Name;
                }

                subNodes.Add(new ScoreGroupNode(
                    name: sg.Key,
                    children: rows,
                    pieceCount: subPieces.Count,
                    totalSeconds: subPieces.Sum(p => p.DurationSeconds),
                    isTopGroup: false,
                    isExpanded: autoExpand,
                    subgroupKey: sg.Key,
                    branchSummary: brTxt,
                    scriptName: scrTxt));
            }

            ScoreTreeNodes.Add(new ScoreGroupNode(
                name: grp.Key.Display,
                children: subNodes,
                pieceCount: grp.Count(),
                totalSeconds: grp.Sum(x => x.Piece.DurationSeconds),
                isTopGroup: true,
                isExpanded: autoExpand));
        }

        SelectedScoreCategory = ScoreTreeNodes.FirstOrDefault(g => g.Name == prevCategory)
            ?? ScoreTreeNodes.FirstOrDefault();

        double totalHours = matches.Sum(x => x.Piece.DurationSeconds) / 3600.0;
        ScoreCountText = $"{matches.Count:N0} of {_scoreCache.Pieces.Count:N0} pieces, {totalHours:F1} h";
    }

    private void RefreshMissionList()
    {
        MissionEntries.Clear();
        OnPropertyChanged(nameof(HasMissionScan));
        string q = MissionSearch?.Trim() ?? string.Empty;
        bool Matches(MissionScriptEntry m)
        {
            if (string.IsNullOrEmpty(q)) return true;
            return m.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || m.ScoreSubgroup.Contains(q, StringComparison.OrdinalIgnoreCase)
                || m.MatchedEvents.Any(e => e.EventName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        if (_missionCache is not null)
        {
            foreach (var m in _missionCache.Missions)
            {
                if (OnlyMatchedMissions && m.MatchedEvents.Count == 0) continue;
                if (!Matches(m)) continue;
                MissionEntries.Add(m);
            }
        }

        // Include [Score] subgroup entries for multi-piece score subgroups even without scripts
        var linked = MissionEntries.Select(m => m.ScoreSubgroup).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in _scoreCache.Pieces.GroupBy(p => p.Subgroup, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(grp.Key) || linked.Contains(grp.Key)) continue;
            var list = grp.ToList();
            if (list.Count < 2) continue;
            var synth = new MissionScriptEntry
            {
                Id = $"score:{grp.Key}",
                Name = $"[Score] {grp.Key}",
                Format = "score",
                ScoreSubgroup = grp.Key,
                Branches = MissionMixEngine.SuggestBranches(list),
            };
            if (!Matches(synth)) continue;
            MissionEntries.Add(synth);
        }
    }

    private void RecalculateBranchDuration()
    {
        var byName = _scoreCache.Pieces.Where(p => !string.IsNullOrEmpty(p.Name))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var mode = ParseSelectedTransitionMode();
        double total = 0;
        ScorePiece? prev = null;
        bool prevSilence = true;
        foreach (var row in BranchSequenceItems)
        {
            string item = row.Token;
            if (item == MissionMixEngine.SilenceToken)
            {
                total += 2.0;
                prev = null;
                prevSilence = true;
                continue;
            }
            if (!byName.TryGetValue(item, out var piece))
            {
                continue;
            }

            double dur = piece.DurationSeconds;
            if (!prevSilence && prev is not null && mode != BranchTransitionMode.HardCut)
            {
                if (mode == BranchTransitionMode.Pause2s)
                {
                    total += 2.0;
                }
                else
                {
                    double xf = 1.5;
                    if (mode == BranchTransitionMode.Auto
                        && prev.Bpm >= 20.0 && piece.Bpm >= 20.0
                        && Math.Abs(prev.Bpm - piece.Bpm) <= 2.0)
                    {
                        int bpb = prev.Parts.FirstOrDefault()?.BeatsPerBar ?? 4;
                        xf = Math.Clamp(bpb * (60.0 / (0.5 * (prev.Bpm + piece.Bpm))), 0.5, 4.0);
                    }
                    double maxXf = Math.Min(prev.DurationSeconds, dur) * 0.45;
                    total -= Math.Min(xf, maxXf);
                }
            }
            total += dur;
            prev = piece;
            prevSilence = false;
        }
        BranchTotalDuration = StreamRowItem.FormatClock(Math.Max(0, total));
    }

    private void ApplyNamesToLoadedStreams()
    {
        foreach (var s in _allStreams)
        {
            var rec = _nameStore.Get(s.StreamId);
            if (rec is not null)
            {
                if (!string.IsNullOrEmpty(rec.Title)) s.Title = rec.Title;
                if (!string.IsNullOrEmpty(rec.Artist)) s.Artist = rec.Artist;
            }
        }
        RefreshFilteredStreams();
    }

    private ExportFormat ParseSelectedFormat()
    {
        if (SelectedExportFormat.StartsWith("WAV", StringComparison.OrdinalIgnoreCase)) return ExportFormat.Wav;
        if (SelectedExportFormat.StartsWith("FLAC", StringComparison.OrdinalIgnoreCase)) return ExportFormat.Flac;
        if (SelectedExportFormat.StartsWith("MP3", StringComparison.OrdinalIgnoreCase)) return ExportFormat.Mp3;
        if (SelectedExportFormat.StartsWith("Audacity", StringComparison.OrdinalIgnoreCase)) return ExportFormat.AudacityLof;
        return ExportFormat.Opus;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
    }

    /// <summary>
    /// Python <c>awc_tool._station</c> fallback: the custom name of the stream's group from
    /// <c>groups.json</c> (<c>_gname</c>), empty when unset or when the name looks like a station mix (" + ").
    /// </summary>
    private string GroupStationFallback(StreamRowItem stream)
    {
        string name = string.Empty;
        var groupNames = NextJson.LoadOrDefault(_paths.GroupNamesFile, () => new GroupNamesDto());
        if (groupNames.Groups.TryGetValue(Path.GetFullPath(stream.ContainerPath).ToLowerInvariant(), out var byGroup)
            && byGroup.TryGetValue(stream.PhysicalGroup.ToString(), out var custom)
            && !string.IsNullOrWhiteSpace(custom))
        {
            name = custom;
        }
        return name.Contains(" + ", StringComparison.Ordinal) ? string.Empty : name;
    }

    /// <summary>
    /// Python <c>awc_tool._cue_label</c>: the name of the track that starts at marker <paramref name="trackId"/> —
    /// the linked standalone AWC's name store record, else the game's text table entry
    /// (<c>"Artist – Title"</c> via <c>texts.pretty</c>), else <c>cue_track</c>.
    /// </summary>
    private string CueLabel(uint linkStreamId, int trackId)
    {
        if (linkStreamId != 0)
        {
            var linkRec = _nameStore.Get(linkStreamId);
            if (!string.IsNullOrEmpty(linkRec?.Label)) return linkRec.Label;
        }
        if (_gameTitles.TryGetValue(trackId, out var pair))
        {
            string title = TextTableReader.Pretty(pair.Title);
            string artist = TextTableReader.Pretty(pair.Artist);
            string label = !string.IsNullOrEmpty(artist) ? $"{artist} \u2013 {title}" : title;
            if (!string.IsNullOrEmpty(label)) return label;
        }
        return I18n.Tr("cue_track", trackId);
    }

    private void OnPlaybackTick(object? sender, EventArgs e)
    {
        if (!_audioHost.HasTrack || IsDraggingSeek) return;
        double pos = _audioHost.PositionSeconds;
        double dur = _audioHost.DurationSeconds;
        SeekMaximum = Math.Max(1.0, dur);
        SeekPosition = Math.Clamp(pos, 0.0, SeekMaximum);
        UpdateTimeDisplay(pos, dur);
        if (_activeBranchProvider is not null)
        {
            UpdateActiveBranchHighlight();
        }
    }

    private void UpdateTimeDisplay(double pos, double dur)
    {
        double rem = Math.Max(0.0, dur - pos);
        TimeDisplay = _timeDisplayMode switch
        {
            1 => $"-{StreamRowItem.FormatClock(rem)} / {StreamRowItem.FormatClock(dur)}",
            2 => StreamRowItem.FormatClock(pos),
            _ => $"{StreamRowItem.FormatClock(pos)} / {StreamRowItem.FormatClock(dur)}",
        };
    }

    private void BeginWork(string message)
    {
        _workCts?.Cancel();
        _workCts = new CancellationTokenSource();
        IsBusy = true;
        ProgressValue = 0;
        StatusText = message;
    }

    private void EndWork()
    {
        IsBusy = false;
        ProgressValue = 1.0;
    }

    private void SaveSettings() => NextJson.Save(_paths.ToolSettingsFile, _settings);

    public void Dispose()
    {
        _playbackTimer.Stop();
        _workCts?.Cancel();
        _audioHost.Dispose();
    }
}
