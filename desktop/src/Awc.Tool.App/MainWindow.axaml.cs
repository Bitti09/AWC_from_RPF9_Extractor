using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Awc.Audio;
using Awc.Tool.App.ViewModels;
using Awc.UI.Common.Services;

namespace Awc.Tool.App;

public partial class MainWindow : Window
{
    public ToolMainViewModel ViewModel { get; }

    public MainWindow()
    {
        InitializeComponent();
        ViewModel = new ToolMainViewModel();
        DataContext = ViewModel;
        SeekSlider.AddHandler(InputElement.PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel);
        SeekSlider.AddHandler(InputElement.PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel);
        SeekSlider.AddHandler(InputElement.PointerCaptureLostEvent, OnSeekCaptureLost, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
        Closed += (_, _) => ViewModel.Dispose();
    }

    private async void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new ToolSettingsWindow(ViewModel);
        await dlg.ShowDialog(this);
    }

    private async void OnScanFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Scan folder for RPF9 / AWC");
        if (!string.IsNullOrEmpty(folder))
        {
            await ViewModel.ScanPathsAsync([folder]);
        }
    }

    private async void OnOpenFilesClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageDialogService.PickFilesAsync(this, "Open RPF9 / AWC files", true,
            ("RPF9 / AWC", ["*.rpf", "*.awc"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            await ViewModel.ScanPathsAsync(files);
        }
    }

    private async void OnPickOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select export output folder");
        if (!string.IsNullOrEmpty(folder))
        {
            ViewModel.OutputFolder = folder;
        }
    }

    private async void OnImportNamesClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageDialogService.PickFilesAsync(this, "Import track names", false,
            ("Name lists", ["*.csv", "*.tsv", "*.txt", "*.json"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            await ViewModel.ImportNamesFromFileAsync(files[0]);
        }
    }

    private async void OnImportCreditsClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageDialogService.PickFilesAsync(this, "Select saved credits HTML page", false,
            ("HTML", ["*.html", "*.htm"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            await ViewModel.ImportCreditsHtmlAsync(files[0]);
        }
    }

    private async void OnExtractSelectedClick(object? sender, RoutedEventArgs e) =>
        await ViewModel.ExtractSelectedAsync();

    private async void OnExtractWavClick(object? sender, RoutedEventArgs e) =>
        await ViewModel.ExtractSelectedAsync(ExportFormat.Wav);

    private async void OnExtractFlacClick(object? sender, RoutedEventArgs e) =>
        await ViewModel.ExtractSelectedAsync(ExportFormat.Flac);

    private void OnStreamDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.SelectedStream is not null)
        {
            ViewModel.PlaySelectedStreamCommand.Execute(null);
        }
    }

    private void OnScoreDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.SelectedScorePiece is not null)
        {
            ViewModel.PlaySelectedScorePieceCommand.Execute(null);
        }
    }

    private void OnScoreStemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.SelectedScoreStem is not null)
        {
            ViewModel.PlaySelectedScoreStemCommand.Execute(null);
        }
    }

    private void OnSeekPointerPressed(object? sender, PointerPressedEventArgs e) =>
        ViewModel.IsDraggingSeek = true;

    private void OnSeekPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ViewModel.IsDraggingSeek) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ViewModel.IsDraggingSeek = false;
            ViewModel.SeekTo(SeekSlider.Value);
        });
    }

    private void OnSeekCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ViewModel.IsDraggingSeek) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ViewModel.IsDraggingSeek = false;
            ViewModel.SeekTo(SeekSlider.Value);
        });
    }

    private async void OnExportStreamNamesClick(object? sender, RoutedEventArgs e)
    {
        string? path = await StorageDialogService.PickSaveFileAsync(this, "Export stream names CSV", "stream_names.csv", "csv",
            ("CSV", ["*.csv"]));
        if (!string.IsNullOrEmpty(path))
        {
            ViewModel.ExportStreamNameTemplate(path);
        }
    }

    private async void OnExportScoreNamesClick(object? sender, RoutedEventArgs e)
    {
        string? path = await StorageDialogService.PickSaveFileAsync(this, "Export score names CSV", "score_names.csv", "csv",
            ("CSV", ["*.csv"]));
        if (!string.IsNullOrEmpty(path))
        {
            ViewModel.ExportScoreNamesCsv(path);
        }
    }

    private async void OnPickScriptsFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select decompiled scripts folder");
        if (!string.IsNullOrEmpty(folder))
        {
            ViewModel.ScriptsFolder = folder;
        }
    }

    private async void OnPickExtraNamesClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageDialogService.PickFilesAsync(this, "Select extra names file", false,
            ("Name lists", ["*.txt", "*.tsv", "*.csv"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            ViewModel.ExtraNamesPath = files[0];
        }
    }

    private async void OnExportMissionMarkdownClick(object? sender, RoutedEventArgs e)
    {
        string? path = await StorageDialogService.PickSaveFileAsync(this, "Export Mission Mixes Markdown", "mission_mixes.md", "md",
            ("Markdown", ["*.md"]));
        if (!string.IsNullOrEmpty(path))
        {
            ViewModel.ExportMissionMarkdown(path);
        }
    }

    private async void OnPickRpfClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageDialogService.PickFilesAsync(this, "Select RPF9 archive", false,
            ("RPF9 archive", ["*.rpf"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            ViewModel.RpfArchivePath = files[0];
        }
    }
}
