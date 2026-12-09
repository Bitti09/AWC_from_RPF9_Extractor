using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Awc.Radio.App.ViewModels;
using Awc.UI.Common.Services;

namespace Awc.Radio.App;

public partial class SettingsWindow : Window
{
    private readonly RadioMainViewModel? _vm;
    private readonly DispatcherTimer? _debugTimer;

    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(RadioMainViewModel vm) : this()
    {
        _vm = vm;
        DataContext = vm;
        vm.RefreshAudioDebug();
        vm.RefreshLogText();

        _debugTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _debugTimer.Tick += (_, _) =>
        {
            _vm.RefreshAudioDebug();
            _vm.RefreshLogText();
        };
        _debugTimer.Start();
        Closed += (_, _) => _debugTimer.Stop();
    }

    private async void OnPickRpfClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageDialogService.PickFilesAsync(this, "Select audio.rpf", false,
            ("RPF9 archive", ["*.rpf"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            _vm.UpdateArchivePaths(files[0], null);
        }
    }

    private async void OnPickTtpfClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageDialogService.PickFilesAsync(this, "Select ttdb_ui.ttpf", false,
            ("Texture pool", ["*.ttpf"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            _vm.UpdateArchivePaths(null, files[0]);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
