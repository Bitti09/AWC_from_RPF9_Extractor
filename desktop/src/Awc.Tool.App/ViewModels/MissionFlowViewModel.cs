using System.Collections.ObjectModel;
using Avalonia.Threading;
using Awc.Core.Games;
using Awc.Core.Storage;
using Awc.Tool.App.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Awc.Tool.App.ViewModels;

public sealed record ScriptCallRow(string Action, string Offset, string HashHex, string EventName);

public sealed partial class BranchSequenceRow : ObservableObject
{
    public string Token { get; }
    public string Label { get; }
    [ObservableProperty] private bool _isPlaying;
    public string PlayingGlyph => IsPlaying ? "▸" : string.Empty;
    public string DisplayText => Label;

    public BranchSequenceRow(string token, string label)
    {
        Token = token;
        Label = label;
    }

    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayingGlyph));
}

/// <summary>
/// Capability sub-ViewModel backing the optional Mission Mixes &amp; Branch Builder tab,
/// including the interactive Flow Graph, ordered Script Calls table, and Branch Sequence Builder.
/// Activated whenever the selected game plugin declares <see cref="GameCapabilities.MissionFlow"/>
/// and implements <see cref="IMissionFlowProvider"/>.
/// </summary>
public sealed partial class MissionFlowViewModel : ObservableObject
{
    private readonly AppPaths _paths;
    private readonly ScoreTabViewModel _scoreTab;
    private readonly Action<string> _setStatus;
    private readonly Action<double> _setProgress;
    private readonly Func<string, CancellationToken> _beginWork;
    private readonly Action _endWork;

    public IMissionFlowProvider? Provider { get; private set; }
    public bool IsAvailable => Provider is not null;
    public MissionScanResult? Cache { get; private set; }
    public string SilenceToken => Provider?.SilenceToken ?? "_SILENCE_";

    public ObservableCollection<MissionScriptEntry> FilteredMissions { get; } = [];
    public ObservableCollection<ScriptCallRow> SelectedMissionCalls { get; } = [];
    public ObservableCollection<BranchPreset> ActiveBranches { get; } = [];
    public ObservableCollection<BranchSequenceRow> BranchSequenceItems { get; } = [];

    [ObservableProperty] private string _scriptsFolder = string.Empty;
    [ObservableProperty] private string _extraNamesPath = string.Empty;
    [ObservableProperty] private string _search = string.Empty;
    [ObservableProperty] private bool _onlyMatched = true;
    [ObservableProperty] private MissionScriptEntry? _selectedMission;
    [ObservableProperty] private BranchPreset? _selectedBranch;
    [ObservableProperty] private int _selectedSequenceIndex = -1;
    [ObservableProperty] private FlowGraphData? _flowGraph;
    [ObservableProperty] private int _flowGraphHighlightVersion;
    [ObservableProperty] private string _branchTotalDuration = "0:00";
    [ObservableProperty] private string _scriptCallsHeader = "Script Calls";

    public bool HasScan => Cache is { Missions.Count: > 0 };

    public MissionFlowViewModel(
        AppPaths paths,
        ScoreTabViewModel scoreTab,
        Action<string> setStatus,
        Action<double> setProgress,
        Func<string, CancellationToken> beginWork,
        Action endWork)
    {
        _paths = paths;
        _scoreTab = scoreTab;
        _setStatus = setStatus;
        _setProgress = setProgress;
        _beginWork = beginWork;
        _endWork = endWork;
    }

    public void SetPlugin(IGamePlugin? plugin)
    {
        Provider = plugin.HasCapability(GameCapabilities.MissionFlow) ? plugin as IMissionFlowProvider : null;
        OnPropertyChanged(nameof(Provider));
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(SilenceToken));
        LoadCached();
    }

    partial void OnSearchChanged(string value) => RefreshFiltered();
    partial void OnOnlyMatchedChanged(bool value) => RefreshFiltered();

    partial void OnSelectedMissionChanged(MissionScriptEntry? value)
    {
        SelectedMissionCalls.Clear();
        ActiveBranches.Clear();
        BranchSequenceItems.Clear();

        if (value is null)
        {
            ScriptCallsHeader = "Script Calls";
            FlowGraph = null;
            UpdateBranchDuration();
            return;
        }

        var nameByHash = value.MatchedEvents
            .GroupBy(e => e.Hash)
            .ToDictionary(g => g.Key, g => g.First().EventName);

        foreach (var call in value.OrderedCalls)
        {
            string eventName = nameByHash.TryGetValue(call.Hash, out string? ev) ? ev : string.Empty;
            SelectedMissionCalls.Add(new ScriptCallRow(
                call.Action.ToString(),
                $"0x{call.Offset:X}",
                $"{call.Hash:X8}",
                eventName));
        }

        ScriptCallsHeader = $"Script Calls ({SelectedMissionCalls.Count})";

        var subgroupPieces = string.IsNullOrWhiteSpace(value.ScoreSubgroup)
            ? []
            : _scoreTab.Cache.Pieces
                .Where(p => string.Equals(p.Subgroup, value.ScoreSubgroup, StringComparison.OrdinalIgnoreCase))
                .ToList();

        if (Provider is { } provider)
        {
            var presets = value.Branches.Count > 0
                ? value.Branches
                : !string.IsNullOrWhiteSpace(value.ScoreSubgroup)
                    ? provider.BranchesForSubgroup(value.ScoreSubgroup, subgroupPieces, Cache)
                    : provider.SuggestBranches(subgroupPieces);

            foreach (var preset in presets)
            {
                ActiveBranches.Add(preset);
            }
        }

        SelectedBranch = ActiveBranches.FirstOrDefault();
        RebuildFlowGraph();
    }

    partial void OnSelectedBranchChanged(BranchPreset? value)
    {
        BranchSequenceItems.Clear();
        if (value is not null)
        {
            foreach (string token in value.Items)
            {
                BranchSequenceItems.Add(new BranchSequenceRow(token, FormatTokenLabel(token)));
            }
        }

        UpdateBranchDuration();
        SyncFlowGraphSelection();
    }

    public void LoadCached()
    {
        Cache = Provider?.LoadCached(_paths);
        if (Cache is not null)
        {
            if (!string.IsNullOrWhiteSpace(Cache.ScriptsDir) && string.IsNullOrWhiteSpace(ScriptsFolder))
                ScriptsFolder = Cache.ScriptsDir;
            if (!string.IsNullOrWhiteSpace(Cache.NamesPath) && string.IsNullOrWhiteSpace(ExtraNamesPath))
                ExtraNamesPath = Cache.NamesPath;
        }

        OnPropertyChanged(nameof(HasScan));
        RefreshFiltered();
    }

    [RelayCommand]
    public async Task ScanScriptsAsync()
    {
        if (Provider is not { } mission)
        {
            _setStatus("Active game plugin does not support mission flow scanning.");
            return;
        }

        if (string.IsNullOrWhiteSpace(ScriptsFolder) || !Directory.Exists(ScriptsFolder))
        {
            _setStatus("Select a valid scripts folder first.");
            return;
        }

        var ct = _beginWork("Scanning mission scripts…");
        try
        {
            Cache = await Task.Run(() => mission.ScanScripts(
                ScriptsFolder,
                string.IsNullOrWhiteSpace(ExtraNamesPath) ? null : ExtraNamesPath,
                _scoreTab.Cache,
                _paths,
                (p, msg) => Dispatcher.UIThread.Post(() =>
                {
                    _setProgress(p);
                    _setStatus(msg);
                }),
                ct), ct);
            OnPropertyChanged(nameof(HasScan));
            RefreshFiltered();
            _setStatus($"Scanned {Cache.Missions.Count:N0} mission script(s) ({Cache.MatchedCount:N0} matched).");
        }
        catch (OperationCanceledException)
        {
            _setStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            _setStatus($"Mission scan failed: {ex.Message}");
        }
        finally
        {
            _endWork();
        }
    }

    public void ExportMarkdown(string outputPath)
    {
        if (Provider is not { } mission || Cache is null || string.IsNullOrWhiteSpace(outputPath)) return;
        mission.ExportMarkdown(Cache, outputPath);
        _setStatus($"Exported mission report to {Path.GetFileName(outputPath)}.");
    }

    [RelayCommand]
    public void MoveSequenceUp()
    {
        int idx = SelectedSequenceIndex;
        if (idx <= 0 || idx >= BranchSequenceItems.Count) return;
        var item = BranchSequenceItems[idx];
        BranchSequenceItems.RemoveAt(idx);
        BranchSequenceItems.Insert(idx - 1, item);
        SelectedSequenceIndex = idx - 1;
    }

    [RelayCommand]
    public void MoveSequenceDown()
    {
        int idx = SelectedSequenceIndex;
        if (idx < 0 || idx >= BranchSequenceItems.Count - 1) return;
        var item = BranchSequenceItems[idx];
        BranchSequenceItems.RemoveAt(idx);
        BranchSequenceItems.Insert(idx + 1, item);
        SelectedSequenceIndex = idx + 1;
    }

    [RelayCommand]
    public void AddSilencePause()
    {
        int at = SelectedSequenceIndex >= 0 ? SelectedSequenceIndex + 1 : BranchSequenceItems.Count;
        BranchSequenceItems.Insert(at, new BranchSequenceRow(SilenceToken, "— Silence pause (2 s) —"));
        SelectedSequenceIndex = at;
        UpdateBranchDuration();
    }

    [RelayCommand]
    public void RemoveSequenceItem()
    {
        int idx = SelectedSequenceIndex;
        if (idx < 0 || idx >= BranchSequenceItems.Count) return;
        BranchSequenceItems.RemoveAt(idx);
        SelectedSequenceIndex = Math.Min(idx, BranchSequenceItems.Count - 1);
        UpdateBranchDuration();
        SyncFlowGraphSelection();
    }

    public void ToggleFlowGraphToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token == SilenceToken) return;
        var existing = BranchSequenceItems.FirstOrDefault(r => string.Equals(r.Token, token, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            BranchSequenceItems.Remove(existing);
        }
        else
        {
            BranchSequenceItems.Add(new BranchSequenceRow(token, FormatTokenLabel(token)));
        }

        UpdateBranchDuration();
        SyncFlowGraphSelection();
    }

    public IReadOnlyList<BranchSegment> BuildSequenceParts() =>
        BranchSequenceItems.Select(r => new BranchSegment(r.Token, r.Label)).ToList();

    public ScorePiece? BuildBranchScorePiece()
    {
        var parts = new List<ScorePart>();
        foreach (var row in BranchSequenceItems)
        {
            if (row.Token == SilenceToken)
            {
                parts.Add(new ScorePart { Name = "Silence", DurationSeconds = 2.0 });
                continue;
            }

            var piece = FindPieceByToken(row.Token);
            if (piece is null) continue;
            parts.AddRange(piece.Parts);
        }

        if (parts.Count == 0) return null;
        return new ScorePiece
        {
            Title = SelectedBranch?.Label ?? SelectedMission?.Name ?? "Branch Mix",
            Subgroup = SelectedMission?.ScoreSubgroup ?? string.Empty,
            Parts = parts,
            PartCount = parts.Count,
            DurationSeconds = parts.Sum(p => p.DurationSeconds),
        };
    }

    public sealed record BranchSegment(string Token, string Label);

    private void RebuildFlowGraph()
    {
        var branches = ActiveBranches
            .Select(b => (b.Label, Items: b.Items.Where(t => t != SilenceToken).ToList()))
            .Where(b => b.Items.Count > 0)
            .ToList();

        if (branches.Count == 0)
        {
            FlowGraph = null;
            return;
        }

        var nodes = new List<FlowGraphNode>
        {
            new() { Id = "START", Label = SelectedMission?.Name ?? "Start", Kind = FlowNodeKind.Start, Column = 0, Row = 0 },
        };
        var edges = new List<FlowGraphEdge>();
        var selectedTokens = BranchSequenceItems.Select(r => r.Token).ToHashSet(StringComparer.OrdinalIgnoreCase);

        int maxCol = 1;
        for (int r = 0; r < branches.Count; r++)
        {
            string prevId = "START";
            for (int c = 0; c < branches[r].Items.Count; c++)
            {
                string tok = branches[r].Items[c];
                string nodeId = $"B{r}_C{c}_{tok}";
                var piece = FindPieceByToken(tok);
                nodes.Add(new FlowGraphNode
                {
                    Id = nodeId,
                    Token = tok,
                    Label = piece?.Title ?? tok,
                    SubLabel = piece?.DurationText ?? string.Empty,
                    Kind = FlowNodeKind.Section,
                    IsPlayable = true,
                    IsSelected = selectedTokens.Contains(tok),
                    Column = c + 1,
                    Row = r,
                });
                edges.Add(new FlowGraphEdge
                {
                    FromId = prevId,
                    ToId = nodeId,
                    Label = c == 0 ? branches[r].Label : string.Empty,
                });
                prevId = nodeId;
                maxCol = Math.Max(maxCol, c + 1);
            }
        }

        string endId = "END";
        nodes.Add(new FlowGraphNode { Id = endId, Label = "End", Kind = FlowNodeKind.End, Column = maxCol + 1, Row = 0 });
        for (int r = 0; r < branches.Count; r++)
        {
            int lastIdx = branches[r].Items.Count - 1;
            string lastId = $"B{r}_C{lastIdx}_{branches[r].Items[lastIdx]}";
            edges.Add(new FlowGraphEdge { FromId = lastId, ToId = endId });
        }

        FlowGraph = new FlowGraphData { Nodes = nodes, Edges = edges };
        FlowGraphHighlightVersion++;
    }

    private void SyncFlowGraphSelection()
    {
        if (FlowGraph is null) return;
        var selected = BranchSequenceItems.Select(r => r.Token).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var node in FlowGraph.Nodes)
        {
            if (node.IsPlayable)
            {
                node.IsSelected = selected.Contains(node.Token);
            }
        }
        FlowGraphHighlightVersion++;
    }

    private void UpdateBranchDuration()
    {
        double total = 0.0;
        foreach (var row in BranchSequenceItems)
        {
            total += row.Token == SilenceToken ? 2.0 : FindPieceByToken(row.Token)?.DurationSeconds ?? 0.0;
        }
        BranchTotalDuration = StreamRowItem.FormatClock(total);
    }

    private ScorePiece? FindPieceByToken(string token) =>
        _scoreTab.Cache.Pieces.FirstOrDefault(p =>
            string.Equals(p.Id, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Name, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.Title, token, StringComparison.OrdinalIgnoreCase));

    private string FormatTokenLabel(string token)
    {
        if (token == SilenceToken) return "— Silence pause (2 s) —";
        var piece = FindPieceByToken(token);
        return piece is not null ? $"{piece.Title} ({piece.DurationText})" : token;
    }

    private void RefreshFiltered()
    {
        FilteredMissions.Clear();
        if (Cache is null) return;
        string q = Search.Trim();
        foreach (var m in Cache.Missions)
        {
            if (OnlyMatched && m.MatchedEvents.Count == 0 && string.IsNullOrEmpty(m.ScoreSubgroup)) continue;
            if (!string.IsNullOrEmpty(q)
                && !m.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !m.ScoreSubgroup.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredMissions.Add(m);
        }
    }
}
