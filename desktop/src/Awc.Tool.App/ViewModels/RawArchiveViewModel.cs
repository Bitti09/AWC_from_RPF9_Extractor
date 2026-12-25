using System.Collections.ObjectModel;
using Avalonia.Threading;
using Awc.Core.Games;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Awc.Tool.App.ViewModels;

/// <summary>
/// Capability sub-ViewModel backing the optional Raw Archive Browser tab.
/// Activated whenever the selected game plugin declares <see cref="GameCapabilities.RawArchiveBrowser"/>
/// and implements <see cref="IRawArchiveBrowser"/>.
/// </summary>
public sealed partial class RawArchiveViewModel : ObservableObject
{
    private readonly Action<string> _setStatus;
    private readonly Action<double> _setProgress;
    private readonly Func<string, CancellationToken> _beginWork;
    private readonly Action _endWork;
    private IReadOnlyList<ArchiveBrowseEntry> _allEntries = [];

    public IRawArchiveBrowser? Provider { get; private set; }
    public string SourceLabel => Provider?.SourceLabel ?? "Archive:";
    public string IdColumnHeader => Provider?.IdColumnHeader ?? "ID / Hash";
    public bool IsAvailable => Provider is not null;

    public ObservableCollection<ArchiveBrowseEntry> Entries { get; } = [];
    public ObservableCollection<string> TypeOptions { get; } = ["All types"];

    [ObservableProperty] private string _archivePath = string.Empty;
    [ObservableProperty] private string _selectedType = "All types";
    [ObservableProperty] private ArchiveBrowseEntry? _selectedEntry;
    [ObservableProperty] private string _summaryText = string.Empty;

    public RawArchiveViewModel(
        Action<string> setStatus,
        Action<double> setProgress,
        Func<string, CancellationToken> beginWork,
        Action endWork)
    {
        _setStatus = setStatus;
        _setProgress = setProgress;
        _beginWork = beginWork;
        _endWork = endWork;
    }

    public void SetPlugin(IGamePlugin? plugin)
    {
        Provider = plugin.HasCapability(GameCapabilities.RawArchiveBrowser) ? plugin as IRawArchiveBrowser : null;
        OnPropertyChanged(nameof(Provider));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(IdColumnHeader));
        OnPropertyChanged(nameof(IsAvailable));
    }

    partial void OnSelectedTypeChanged(string value) => RefreshFiltered();

    [RelayCommand]
    public async Task ScanArchiveAsync()
    {
        if (Provider is not { } browser)
        {
            _setStatus("Active game plugin does not support raw archive browsing.");
            return;
        }

        if (string.IsNullOrWhiteSpace(ArchivePath) || (!File.Exists(ArchivePath) && !Directory.Exists(ArchivePath)))
        {
            _setStatus("Select a valid archive first.");
            return;
        }

        var ct = _beginWork($"Scanning {Path.GetFileName(ArchivePath)}…");
        try
        {
            var items = await Task.Run(() => browser.Scan(
                ArchivePath,
                (p, msg) => Dispatcher.UIThread.Post(() =>
                {
                    _setProgress(p);
                    _setStatus(msg);
                }),
                ct), ct);

            _allEntries = items;
            TypeOptions.Clear();
            TypeOptions.Add("All types");
            foreach (var grp in items.GroupBy(e => e.DetectedType, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
            {
                TypeOptions.Add(grp.Key);
            }
            SelectedType = "All types";
            RefreshFiltered();
            _setStatus($"Scanned {items.Count:N0} archive entry/entries.");
        }
        catch (OperationCanceledException)
        {
            _setStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            _setStatus($"Archive scan failed: {ex.Message}");
        }
        finally
        {
            _endWork();
        }
    }

    public async Task ExtractSelectedAsync(string targetPath)
    {
        if (Provider is not { } browser || SelectedEntry is not { } entry || string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        var ct = _beginWork("Extracting archive entry…");
        try
        {
            await Task.Run(() => browser.ExtractEntry(ArchivePath, entry, targetPath), ct);
            _setStatus($"Extracted {Path.GetFileName(targetPath)}.");
        }
        catch (Exception ex)
        {
            _setStatus($"Extract failed: {ex.Message}");
        }
        finally
        {
            _endWork();
        }
    }

    public async Task ExtractAllAsync(string outputDir)
    {
        if (Provider is not { } browser || Entries.Count == 0 || string.IsNullOrWhiteSpace(outputDir))
        {
            return;
        }

        var snapshot = Entries.ToList();
        var ct = _beginWork($"Extracting {snapshot.Count:N0} archive entries…");
        try
        {
            int count = await Task.Run(() => browser.ExtractAll(
                ArchivePath,
                snapshot,
                outputDir,
                (p, msg) => Dispatcher.UIThread.Post(() =>
                {
                    _setProgress(p);
                    _setStatus(msg);
                }),
                ct), ct);
            _setStatus($"Extracted {count:N0} archive entry/entries.");
        }
        catch (OperationCanceledException)
        {
            _setStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            _setStatus($"Batch extract failed: {ex.Message}");
        }
        finally
        {
            _endWork();
        }
    }

    private void RefreshFiltered()
    {
        Entries.Clear();
        IEnumerable<ArchiveBrowseEntry> src = _allEntries;
        if (!string.IsNullOrEmpty(SelectedType) && !string.Equals(SelectedType, "All types", StringComparison.OrdinalIgnoreCase))
        {
            src = src.Where(e => string.Equals(e.DetectedType, SelectedType, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var e in src)
        {
            Entries.Add(e);
        }

        SummaryText = $"{Entries.Count:N0} / {_allEntries.Count:N0} entries";
    }
}
