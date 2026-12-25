using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Awc.Audio;
using Awc.Radio.App.ViewModels;
using Awc.UI.Common.Services;

namespace Awc.Radio.App;

public partial class MainWindow : Window
{
    public RadioMainViewModel ViewModel { get; }

    public MainWindow()
    {
        InitializeComponent();
        ViewModel = new RadioMainViewModel();
        DataContext = ViewModel;
        SeekSlider.AddHandler(InputElement.PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel);
        SeekSlider.AddHandler(InputElement.PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel);
        SeekSlider.AddHandler(InputElement.PointerCaptureLostEvent, OnSeekCaptureLost, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
        BuildEqSliders();
        Closed += (_, _) => ViewModel.Dispose();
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

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ViewModel.IsInfoDrawerOpen)
        {
            ViewModel.IsInfoDrawerOpen = false;
            e.Handled = true;
            return;
        }

        if (e.Source is TextBox) return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && ViewModel.SelectedTabIndex == 1)
        {
            if (e.Key == Key.Left)
            {
                ViewModel.PreviousOnDemandTrackCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Right)
            {
                ViewModel.NextOnDemandTrackCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        switch (e.Key)
        {
            case Key.Enter when ViewModel.SelectedTabIndex == 1 && ViewModel.SelectedOnDemandTrack is not null:
                ViewModel.PlayOnDemandTrack(ViewModel.SelectedOnDemandTrack.Track);
                e.Handled = true;
                break;
            case Key.Enter when ViewModel.SelectedTabIndex == 2 && ViewModel.SelectedPodcastEpisode is not null:
                ViewModel.PlayPodcastEpisode(ViewModel.SelectedPodcastEpisode.Track);
                e.Handled = true;
                break;
            case Key.I:
                ViewModel.ToggleInfoDrawerCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Space:
                ViewModel.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up when ViewModel.SelectedTabIndex == 0:
                ViewModel.StepStation(-1);
                e.Handled = true;
                break;
            case Key.Down when ViewModel.SelectedTabIndex == 0:
                ViewModel.StepStation(1);
                e.Handled = true;
                break;
        }
    }

    private async void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(ViewModel);
        await dlg.ShowDialog(this);
    }

    private async void OnQuickPickRpfClick(object? sender, RoutedEventArgs e)
    {
        var exts = ViewModel.ActivePlugin?.FileExtensions.Select(ext => "*" + ext).ToArray() ?? ["*"];
        var files = await StorageDialogService.PickFilesAsync(this, ViewModel.SetupButtonText, false,
            (ViewModel.PrimarySourceLabel, exts), ("All files", ["*"]));
        if (files.Count > 0)
        {
            ViewModel.UpdateArchivePaths(files[0], null);
        }
    }

    private async void OnCopyDrawerJsonClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
        {
            await cb.SetTextAsync(ViewModel.BuildDrawerJson());
            ViewModel.StatusText = "Copied metadata JSON to clipboard.";
        }
    }

    private async void OnPickPackFolderClick(object? sender, RoutedEventArgs e)
    {
        string? folder = await StorageDialogService.PickFolderAsync(this, "Select Android packs output folder");
        if (!string.IsNullOrEmpty(folder))
        {
            ViewModel.PackOutputFolder = folder;
        }
    }

    private void OnOnDemandDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.SelectedOnDemandTrack is not null)
        {
            ViewModel.PlayOnDemandTrack(ViewModel.SelectedOnDemandTrack.Track);
        }
    }

    private void OnPodcastDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.SelectedPodcastEpisode is not null)
        {
            ViewModel.PlayPodcastEpisode(ViewModel.SelectedPodcastEpisode.Track);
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
}
