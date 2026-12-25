using System.Collections.ObjectModel;
using Avalonia.Threading;
using Awc.Core.Games;
using Awc.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Awc.Tool.App.ViewModels;

/// <summary>
/// Capability sub-ViewModel backing the optional Mission Mixes &amp; Branch Builder tab.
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

    public ObservableCollection<MissionScriptEntry> FilteredMissions { get; } = [];

    [ObservableProperty] private string _scriptsFolder = string.Empty;
    [ObservableProperty] private string _extraNamesPath = string.Empty;
    [ObservableProperty] private string _search = string.Empty;
    [ObservableProperty] private bool _onlyMatched = true;
    [ObservableProperty] private MissionScriptEntry? _selectedMission;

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
        LoadCached();
    }

    partial void OnSearchChanged(string value) => RefreshFiltered();
    partial void OnOnlyMatchedChanged(bool value) => RefreshFiltered();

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
