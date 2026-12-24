using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
        FlowGraphControl.NodeClicked += token => _ = ViewModel.PlayFlowGraphTokenAsync(token);
        FlowGraphControl.NodeRightClicked += token => ViewModel.ToggleFlowGraphToken(token);
        Closed += (_, _) => ViewModel.Dispose();
    }

    /// <summary>
    /// Draws the timeline: waveform peak bars, the loop region, and the markers by type
    /// (trackid / beat grid / intro-outro / DJ / other). Clicking a marker's line seeks there.
    /// </summary>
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
            Avalonia.Controls.Canvas.SetLeft(bar, i * barW);
            Avalonia.Controls.Canvas.SetTop(bar, midY - h / 2);
            canvas.Children.Add(bar);
        }

        void Line(double seconds, Avalonia.Media.IBrush brush, double opacity)
        {
            double x = seconds / duration * width;
            if (x < 0 || x > width) return;
            canvas.Children.Add(new Avalonia.Controls.Shapes.Rectangle
            {
                Width = 1.6,
                Height = canvas.Height,
                Fill = brush,
                Opacity = opacity,
            });
            var last = canvas.Children[^1];
            Avalonia.Controls.Canvas.SetLeft(last, x);
            Avalonia.Controls.Canvas.SetTop(last, 0);
            ToolTip.SetTip(last, $"{seconds:0.000} s");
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
            Avalonia.Controls.Canvas.SetLeft(region, x0);
            Avalonia.Controls.Canvas.SetTop(region, 0);
            canvas.Children.Add(region);
        }

        var brushes = new Avalonia.Media.IBrush[]
        {
            new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Gold),          // trackid
            new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.MediumSpringGreen), // beat
            new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.OrangeRed),     // intro/outro
            new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.MediumPurple),  // dj
            new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Gray),          // other
        };
        var markers = ViewModel.MarkerSeconds;
        var kinds = ViewModel.MarkerKinds;
        for (int i = 0; i < markers.Length && i < kinds.Length; i++)
        {
            int kind = (int)Math.Clamp(kinds[i], 0, brushes.Length - 1);
            Line(markers[i], brushes[kind], kind == 1 ? 0.5 : 0.9);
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
        if (await ViewModel.TryDownloadAndImportCreditsAsync())
        {
            return;
        }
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
                Tag = index,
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

    private async void OnPickExtraNamesFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select extra names folder");
        if (!string.IsNullOrEmpty(folder))
        {
            ViewModel.ExtraNamesPath = folder;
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

    private async void OnPickScoreArchiveClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageDialogService.PickFilesAsync(this, "Select audio.rpf", false,
            ("RPF9 archive", ["*.rpf"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            ViewModel.ScoreArchivePath = files[0];
        }
    }

    private async void OnExportScorePacksClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select folder for Android .scorepak files");
        if (!string.IsNullOrEmpty(folder))
        {
            await ViewModel.ExportScorePacksAsync(folder);
        }
    }

    private async void OnImportOpenViNamesClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this,
            "Pick the OpenVI-CE GTA6-StringsDatabase folder (it contains GTA6/ArchiveItems/audio.txt)");
        if (!string.IsNullOrEmpty(folder))
        {
            await ViewModel.ImportOpenViNamesAsync(folder);
        }
    }

    private async void OnOpenScoreLiveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedScorePiece is not { } piece)
        {
            ViewModel.StatusText = "Select a score piece first.";
            return;
        }

        string archive = ViewModel.ScoreArchivePath;
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            ViewModel.StatusText = "Audio archive (audio.rpf) not found.";
            return;
        }

        // Play the piece's own chain (the same order the score branch shows); the score-wide
        // section list is not the mission order and must not drive the pads.
        var window = new ScoreLiveWindow(piece, archive, ViewModel.ScoreFlatHeadroom);
        await window.ShowDialog(this);
    }

    private async void OnOpenScoreMissionFlowClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedScorePiece is not { } piece)
        {
            ViewModel.StatusText = "Select a score piece first.";
            return;
        }

        string archive = ViewModel.ScoreArchivePath;
        if (string.IsNullOrWhiteSpace(archive) || !File.Exists(archive))
        {
            ViewModel.StatusText = "Audio archive (audio.rpf) not found.";
            return;
        }

        var music = ViewModel.ScoreMusic;
        if (music.Scores.Count == 0)
        {
            ViewModel.StatusText = "Re-scan audio.rpf to load score sections for Mission Flow.";
            return;
        }

        // Match the piece to its parent MusicScoreDef by name/subgroup, falling back to the first score.
        var score = music.Scores.FirstOrDefault(s =>
                        !string.IsNullOrWhiteSpace(piece.Subgroup) &&
                        s.Name.Contains(piece.Subgroup, StringComparison.OrdinalIgnoreCase))
                    ?? music.Scores.FirstOrDefault(s =>
                        !string.IsNullOrWhiteSpace(piece.Name) &&
                        s.Sections.Any(sec => sec.Title.Equals(piece.Name, StringComparison.OrdinalIgnoreCase)
                                           || sec.Name.Equals(piece.Name, StringComparison.OrdinalIgnoreCase)))
                    ?? music.Scores[0];

        var window = new ScoreLiveWindow(music, score, archive, ViewModel.ScoreFlatHeadroom,
            displayName: piece.Title, startTitle: piece.Title);
        await window.ShowDialog(this);
    }

    private async void OnContextSetTitleArtistClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedStream is not { } stream) return;
        var res = await ShowTwoFieldPromptAsync("Set title / artist", "Title:", stream.Title, "Artist:", stream.Artist);
        if (res is { } vals)
        {
            ViewModel.RenameStream(stream, vals.First, vals.Second);
        }
    }

    private void OnContextRemoveNameClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedStream is { } stream)
        {
            ViewModel.RemoveStreamName(stream);
        }
    }

    private async void OnContextRenameGroupClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedStreamNode is not StreamGroupNode grp) return;
        var res = await ShowTwoFieldPromptAsync("Rename group", "Group / Station name:", grp.Name, null, null);
        if (res is { } vals && !string.IsNullOrWhiteSpace(vals.First))
        {
            ViewModel.RenameGroup(grp, vals.First);
        }
    }

    private async Task<(string First, string Second)?> ShowTwoFieldPromptAsync(
        string title, string label1, string val1, string? label2, string? val2)
    {
        var tb1 = new TextBox { Text = val1, Margin = new Avalonia.Thickness(0, 4, 0, 10) };
        var tb2 = label2 is not null ? new TextBox { Text = val2 ?? string.Empty, Margin = new Avalonia.Thickness(0, 4, 0, 10) } : null;
        bool ok = false;

        var panel = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label1 });
        panel.Children.Add(tb1);
        if (label2 is not null && tb2 is not null)
        {
            panel.Children.Add(new TextBlock { Text = label2 });
            panel.Children.Add(tb2);
        }

        var dlg = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = panel,
        };

        var btnOk = new Button { Content = "OK", IsDefault = true, Width = 86 };
        var btnCancel = new Button { Content = "Cancel", IsCancel = true, Width = 86 };
        btnOk.Click += (_, _) => { ok = true; dlg.Close(); };
        btnCancel.Click += (_, _) => dlg.Close();

        var btnRow = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnOk);
        panel.Children.Add(btnRow);

        await dlg.ShowDialog(this);
        return ok ? (tb1.Text ?? string.Empty, tb2?.Text ?? string.Empty) : null;
    }
}
