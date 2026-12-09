using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
        Closed += (_, _) => ViewModel.Dispose();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        switch (e.Key)
        {
            case Key.I:
                ViewModel.ToggleInfoDrawerCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Space:
                ViewModel.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up:
                ViewModel.StepStation(-1);
                e.Handled = true;
                break;
            case Key.Down:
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
