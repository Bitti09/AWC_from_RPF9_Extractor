using System.Collections.ObjectModel;
using Avalonia.Threading;
using Awc.Audio;
using Awc.Core.Games;
using Awc.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Awc.Tool.App.ViewModels;

/// <summary>
/// Capability sub-ViewModel backing the optional Interactive Score tab.
/// Activated whenever the selected game plugin declares <see cref="GameCapabilities.InteractiveScore"/>
/// and implements <see cref="IInteractiveScoreProvider"/>.
/// </summary>
public sealed partial class ScoreTabViewModel : ObservableObject
{
    private readonly AppPaths _paths;
    private readonly Action<string> _setStatus;
    private readonly Action<double> _setProgress;
    private readonly Func<string, CancellationToken> _beginWork;
    private readonly Action _endWork;

    public IInteractiveScoreProvider? Provider { get; private set; }
    public IScoreLiveAudioProvider? AudioProvider { get; private set; }
    public bool IsAvailable => Provider is not null;
    public ScoreCacheDocument Cache { get; private set; } = new();

    public ObservableCollection<ScorePiece> FilteredPieces { get; } = [];
    public ObservableCollection<ScoreStemInfo> SelectedPieceStems { get; } = [];

    [ObservableProperty] private string _archivePath = string.Empty;
    [ObservableProperty] private string _search = string.Empty;
    [ObservableProperty] private double _minSeconds = 30.0;
    [ObservableProperty] private bool _flatHeadroom = true;
    [ObservableProperty] private bool _stemsOnly;
    [ObservableProperty] private ScorePiece? _selectedPiece;
    [ObservableProperty] private ScoreStemInfo? _selectedStem;
    [ObservableProperty] private string _summaryText = string.Empty;

    public ScoreTabViewModel(
        AppPaths paths,
        Action<string> setStatus,
        Action<double> setProgress,
        Func<string, CancellationToken> beginWork,
        Action endWork)
    {
        _paths = paths;
        _setStatus = setStatus;
        _setProgress = setProgress;
        _beginWork = beginWork;
        _endWork = endWork;
    }

    public void SetPlugin(IGamePlugin? plugin)
    {
        Provider = plugin.HasCapability(GameCapabilities.InteractiveScore) ? plugin as IInteractiveScoreProvider : null;
        AudioProvider = Provider is not null ? plugin as IScoreLiveAudioProvider : null;
        OnPropertyChanged(nameof(Provider));
        OnPropertyChanged(nameof(AudioProvider));
        OnPropertyChanged(nameof(IsAvailable));
        LoadCached();
    }

    partial void OnSearchChanged(string value) => RefreshFiltered();
    partial void OnMinSecondsChanged(double value) => RefreshFiltered();
    partial void OnStemsOnlyChanged(bool value) => RefreshFiltered();
    partial void OnSelectedPieceChanged(ScorePiece? value)
    {
        SelectedPieceStems.Clear();
        if (value is null) return;
        foreach (var s in value.Stems) SelectedPieceStems.Add(s);
    }

    public void LoadCached()
    {
        Cache = Provider?.LoadCached(_paths) ?? new ScoreCacheDocument();
        if (!string.IsNullOrWhiteSpace(Cache.ArchivePath) && string.IsNullOrWhiteSpace(ArchivePath))
        {
            ArchivePath = Cache.ArchivePath;
        }

        RefreshFiltered();
    }

    [RelayCommand]
    public async Task ScanArchiveAsync()
    {
        if (Provider is not { } score)
        {
            _setStatus("Active game plugin does not support interactive scores.");
            return;
        }

        if (string.IsNullOrWhiteSpace(ArchivePath) || (!File.Exists(ArchivePath) && !Directory.Exists(ArchivePath)))
        {
            _setStatus("Select a valid archive first.");
            return;
        }

        var ct = _beginWork("Scanning interactive score…");
        try
        {
            Cache = await Task.Run(() => score.ScanArchive(
                ArchivePath,
                _paths,
                (p, msg) => Dispatcher.UIThread.Post(() =>
                {
                    _setProgress(p);
                    _setStatus(msg);
                }),
                ct), ct);
            RefreshFiltered();
            _setStatus($"Loaded {Cache.Pieces.Count:N0} score piece(s).");
        }
        catch (OperationCanceledException)
        {
            _setStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            _setStatus($"Score scan failed: {ex.Message}");
        }
        finally
        {
            _endWork();
        }
    }

    public void ExportNamesCsv(string outputPath)
    {
        if (Provider is not { } score || string.IsNullOrWhiteSpace(outputPath)) return;
        score.ExportNamesCsv(Cache, outputPath);
        _setStatus($"Exported score names to {Path.GetFileName(outputPath)}.");
    }

    public void RefreshFiltered()
    {
        FilteredPieces.Clear();
        string q = Search.Trim();
        foreach (var p in Cache.Pieces)
        {
            if (p.DurationSeconds < MinSeconds) continue;
            if (StemsOnly && p.Stems.Count == 0) continue;
            if (!string.IsNullOrEmpty(q)
                && !p.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !p.Subgroup.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredPieces.Add(p);
        }

        SummaryText = $"{FilteredPieces.Count:N0} / {Cache.Pieces.Count:N0} pieces";
    }
}
