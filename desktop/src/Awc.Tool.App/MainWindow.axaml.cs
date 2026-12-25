using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Awc.Audio;
using Awc.Core.Games;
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
        BuildEqSliders();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ToolMainViewModel.WaveformPeaks)
                or nameof(ToolMainViewModel.MarkerSeconds)
                or nameof(ToolMainViewModel.MarkerKinds)
                or nameof(ToolMainViewModel.HasLoopRegion)
                or nameof(ToolMainViewModel.LoopRegionStart)
                or nameof(ToolMainViewModel.LoopRegionEnd))
            {
                Dispatcher.UIThread.Post(DrawWaveform);
            }
        };
        WaveformCanvas.PointerPressed += OnWaveformPointerPressed;
        FlowGraphControl.NodeRightClicked += token => ViewModel.Mission.ToggleFlowGraphToken(token);
        Closed += (_, _) => ViewModel.Dispose();
    }

    private void DrawWaveform()
    {
        var canvas = WaveformCanvas;
        if (canvas is null) return;
        canvas.Children.Clear();
        double width = canvas.Bounds.Width;
        if (width <= 0 || ViewModel.WaveformPeaks.Length == 0) return;
        double duration = Math.Max(0.1, ViewModel.SelectedStream?.DurationSeconds ?? 0);
        if (duration <= 0.1) return;

        double midY = canvas.Height / 2;
        double barW = Math.Max(1.0, width / ViewModel.WaveformPeaks.Length);
        var peakBrush = SeekSlider.Foreground ?? Avalonia.Media.Brushes.Gray;
        for (int i = 0; i < ViewModel.WaveformPeaks.Length; i++)
        {
            double h = Math.Max(1.0, ViewModel.WaveformPeaks[i] * (canvas.Height * 0.45));
            var bar = new Avalonia.Controls.Shapes.Rectangle
            {
                Width = Math.Max(1.0, barW - 0.4),
                Height = h,
                Fill = peakBrush,
                Opacity = 0.55,
            };
            Canvas.SetLeft(bar, i * barW);
            Canvas.SetTop(bar, midY - h / 2);
            canvas.Children.Add(bar);
        }

        if (ViewModel.HasLoopRegion)
        {
            double x0 = ViewModel.LoopRegionStart / duration * width;
            double x1 = Math.Max(x0 + 2, ViewModel.LoopRegionEnd / duration * width);
            var region = new Avalonia.Controls.Shapes.Rectangle
            {
                Width = Math.Max(2, x1 - x0),
                Height = canvas.Height,
                Fill = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(40, 255, 138, 108)),
            };
            Canvas.SetLeft(region, x0);
            Canvas.SetTop(region, 0);
            canvas.Children.Add(region);
        }
    }

    private void OnWaveformPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel.SelectedStream is not { } stream || ViewModel.WaveformPeaks.Length == 0) return;
        var point = e.GetCurrentPoint(WaveformCanvas);
        double width = WaveformCanvas.Bounds.Width;
        if (width <= 0) return;
        double frac = Math.Clamp(point.Position.X / width, 0, 1);
        ViewModel.SeekTo(frac * Math.Max(0.1, stream.DurationSeconds));
    }

    private void OnMarkerDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox lb && lb.SelectedItem is StreamMarkerRow marker
            && double.TryParse(marker.Seconds.Replace(" s", string.Empty, StringComparison.Ordinal),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sec))
        {
            ViewModel.SeekToMarker(sec);
        }
    }

    private async void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new ToolSettingsWindow(ViewModel);
        await dlg.ShowDialog(this);
        ViewModel.RefreshSupportBadges();
    }

    private async void OnScanFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, $"Open folder ({ViewModel.PrimarySourceLabel})");
        if (!string.IsNullOrEmpty(folder))
        {
            await ViewModel.ScanPathsAsync([folder]);
        }
    }

    private async void OnOpenFilesClick(object? sender, RoutedEventArgs e)
    {
        var exts = GameRegistry.GetCombinedFileExtensions().Select(ext => "*" + ext).ToArray();
        var patterns = exts.Length > 0 ? exts : ["*"];
        var files = await StorageDialogService.PickFilesAsync(this, "Open game audio files", true,
            ("Supported game files", patterns), ("All files", ["*"]));
        if (files.Count > 0)
        {
            await ViewModel.ScanPathsAsync(files);
        }
    }

    private async void OnNameImportActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: NameImportAction action }) return;
        string? picked = null;
        if (action.IsFolderPicker)
        {
            picked = await StorageDialogService.PickFolderAsync(this, action.Label);
            if (string.IsNullOrEmpty(picked)) return;
        }
        else if (action.IsSavePicker)
        {
            string ext = action.FileExtensions?.FirstOrDefault()?.TrimStart('.') ?? "csv";
            picked = await StorageDialogService.PickSaveFileAsync(this, action.Label, $"names.{ext}", ext,
                (action.Label, [$"*.{ext}"]));
            if (string.IsNullOrEmpty(picked)) return;
        }
        else if (action.FileExtensions is { Count: > 0 })
        {
            var globs = action.FileExtensions.Select(ext => "*" + ext).ToArray();
            var files = await StorageDialogService.PickFilesAsync(this, action.Label, false,
                (action.Label, globs), ("All files", ["*"]));
            if (files.Count == 0) return;
            picked = files[0];
        }

        await ViewModel.ExecuteNameImportActionAsync(action, picked);
    }

    private async void OnPickOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select export output folder");
        if (!string.IsNullOrEmpty(folder))
        {
            ViewModel.OutputFolder = folder;
        }
    }

    private async void OnExtractSelectedClick(object? sender, RoutedEventArgs e) => await ViewModel.ExtractSelectedAsync();
    private async void OnExtractWavClick(object? sender, RoutedEventArgs e) => await ViewModel.ExtractSelectedAsync(ExportFormat.Wav);
    private async void OnExtractFlacClick(object? sender, RoutedEventArgs e) => await ViewModel.ExtractSelectedAsync(ExportFormat.Flac);

    private void OnStreamDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.SelectedStream is not null)
        {
            ViewModel.PlaySelectedStreamCommand.Execute(null);
        }
    }

    private void OnSeekPointerPressed(object? sender, PointerPressedEventArgs e) => ViewModel.IsDraggingSeek = true;

    private void OnSeekPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ViewModel.IsDraggingSeek) return;
        Dispatcher.UIThread.Post(() =>
        {
            ViewModel.IsDraggingSeek = false;
            ViewModel.SeekTo(SeekSlider.Value);
        });
    }

    private void OnSeekCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ViewModel.IsDraggingSeek) return;
        Dispatcher.UIThread.Post(() =>
        {
            ViewModel.IsDraggingSeek = false;
            ViewModel.SeekTo(SeekSlider.Value);
        });
    }

    private void BuildEqSliders()
    {
        var panel = this.FindControl<StackPanel>("EqSliderPanel");
        if (panel is null) return;
        for (int i = 0; i < NativeAudioHost.EqFrequencies.Length; i++)
        {
            int index = i;
            var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("44,*") };
            var label = new TextBlock
            {
                Text = NativeAudioHost.EqFrequencies[i] >= 1000
                    ? $"{NativeAudioHost.EqFrequencies[i] / 1000:0}k"
                    : $"{NativeAudioHost.EqFrequencies[i]:0}",
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                FontSize = 11,
            };
            var slider = new Slider
            {
                Minimum = -12,
                Maximum = 12,
                Value = ViewModel.GetEqBand(i),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            slider.PropertyChanged += (_, args) =>
            {
                if (args.Property.Name == nameof(Slider.Value)) ViewModel.ApplyEqBand(index, slider.Value);
            };
            Grid.SetColumn(label, 0);
            Grid.SetColumn(slider, 1);
            row.Children.Add(label);
            row.Children.Add(slider);
            panel.Children.Add(row);
        }
    }

    private async void OnPickScoreArchiveClick(object? sender, RoutedEventArgs e)
    {
        var exts = ViewModel.ActivePlugin?.FileExtensions.Select(ext => "*" + ext).ToArray() ?? ["*"];
        var files = await StorageDialogService.PickFilesAsync(this, $"Select {ViewModel.PrimarySourceLabel}", false,
            (ViewModel.PrimarySourceLabel, exts), ("All files", ["*"]));
        if (files.Count > 0) ViewModel.Score.ArchivePath = files[0];
    }

    private async void OnExportScoreNamesClick(object? sender, RoutedEventArgs e)
    {
        string? path = await StorageDialogService.PickSaveFileAsync(this, "Export score names CSV", "score_names.csv", "csv", ("CSV", ["*.csv"]));
        if (!string.IsNullOrEmpty(path)) ViewModel.Score.ExportNamesCsv(path);
    }

    private async void OnOpenScoreLiveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Score.SelectedPiece is not { } piece)
        {
            ViewModel.StatusText = "Select a score piece first.";
            return;
        }

        string archive = ViewModel.Score.ArchivePath;
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            ViewModel.StatusText = $"Archive ({ViewModel.PrimarySourceLabel}) not found.";
            return;
        }

        var window = new ScoreLiveWindow(piece, archive, ViewModel.Score.FlatHeadroom, scoreAudio: ViewModel.Score.AudioProvider);
        await window.ShowDialog(this);
    }

    private async void OnOpenScoreMissionFlowClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Score.SelectedPiece is not { } piece)
        {
            ViewModel.StatusText = "Select a score piece first.";
            return;
        }

        var music = ViewModel.Score.Cache.Music;
        if (music.Scores.Count == 0)
        {
            ViewModel.StatusText = "Scan the score archive first to load sections.";
            return;
        }

        var score = music.Scores.FirstOrDefault(s => !string.IsNullOrWhiteSpace(piece.Subgroup) && s.Name.Contains(piece.Subgroup, StringComparison.OrdinalIgnoreCase))
                    ?? music.Scores[0];
        var window = new ScoreLiveWindow(music, score, ViewModel.Score.ArchivePath, ViewModel.Score.FlatHeadroom,
            displayName: piece.Title, startTitle: piece.Title);
        await window.ShowDialog(this);
    }

    private async void OnPickScriptsFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select scripts folder");
        if (!string.IsNullOrEmpty(folder)) ViewModel.Mission.ScriptsFolder = folder;
    }

    private async void OnPlayBranchClick(object? sender, RoutedEventArgs e)
    {
        var piece = ViewModel.Mission.BuildBranchScorePiece();
        if (piece is null)
        {
            ViewModel.StatusText = "Branch sequence has no playable parts.";
            return;
        }

        string archive = ViewModel.Score.ArchivePath;
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            ViewModel.StatusText = $"Archive ({ViewModel.PrimarySourceLabel}) not found.";
            return;
        }

        var window = new ScoreLiveWindow(piece, archive, ViewModel.Score.FlatHeadroom, sequentialParts: true, scoreAudio: ViewModel.Score.AudioProvider);
        await window.ShowDialog(this);
    }

    private async void OnExportBranchMixClick(object? sender, RoutedEventArgs e)
    {
        var piece = ViewModel.Mission.BuildBranchScorePiece();
        if (piece is null || ViewModel.Score.AudioProvider is not { } scoreAudio)
        {
            ViewModel.StatusText = "Branch sequence has no exportable parts.";
            return;
        }

        string archive = ViewModel.Score.ArchivePath;
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            ViewModel.StatusText = $"Archive ({ViewModel.PrimarySourceLabel}) not found.";
            return;
        }

        string suggested = ExportHelpers.SafeFileName(piece.Title, "branch_mix") + ".wav";
        string? dst = await StorageDialogService.PickSaveFileAsync(this, "Export branch mix WAV", suggested, "wav", ("WAV audio", ["*.wav"]));
        if (string.IsNullOrEmpty(dst)) return;

        ViewModel.StatusText = $"Rendering branch mix to {Path.GetFileName(dst)}…";
        try
        {
            await Task.Run(() =>
            {
                var auto = scoreAudio.LoadAutomation(archive);
                using var provider = scoreAudio.CreateTimelineProvider(archive, piece, ViewModel.Score.FlatHeadroom, auto);
                WavWriter.WriteFloat32(provider, dst);
            });
            ViewModel.StatusText = $"Exported branch mix: {Path.GetFileName(dst)}.";
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Branch mix export failed: {ex.Message}";
        }
    }

    private async void OnExportMissionMarkdownClick(object? sender, RoutedEventArgs e)
    {
        string? path = await StorageDialogService.PickSaveFileAsync(this, "Export mission report", "mission_mixes.md", "md", ("Markdown", ["*.md"]));
        if (!string.IsNullOrEmpty(path)) ViewModel.Mission.ExportMarkdown(path);
    }

    private async void OnPickRawArchiveClick(object? sender, RoutedEventArgs e)
    {
        var exts = ViewModel.RawArchive.Provider?.FileExtensions.Select(ext => "*" + ext).ToArray() ?? ["*"];
        var files = await StorageDialogService.PickFilesAsync(this, "Select archive", false,
            (ViewModel.RawArchive.SourceLabel, exts), ("All files", ["*"]));
        if (files.Count > 0) ViewModel.RawArchive.ArchivePath = files[0];
    }

    private async void OnExtractSelectedRawEntryClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.RawArchive.SelectedEntry is not { } entry) return;
        string suggested = string.IsNullOrEmpty(entry.IdHex) ? $"entry_{entry.Offset:X}.{entry.DetectedType}" : $"{entry.IdHex}.{entry.DetectedType}";
        string? dst = await StorageDialogService.PickSaveFileAsync(this, "Extract archive entry", suggested, entry.DetectedType, ("Entry", ["*"]));
        if (!string.IsNullOrEmpty(dst)) await ViewModel.RawArchive.ExtractSelectedAsync(dst);
    }

    private async void OnExtractAllRawEntriesClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select extraction folder");
        if (!string.IsNullOrEmpty(folder)) await ViewModel.RawArchive.ExtractAllAsync(folder);
    }
}
