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
        var exts = _vm.ActivePlugin?.FileExtensions.Select(ext => "*" + ext).ToArray() ?? ["*"];
        var files = await StorageDialogService.PickFilesAsync(this, $"Select {_vm.PrimarySourceLabel}", false,
            (_vm.PrimarySourceLabel, exts), ("All files", ["*"]));
        if (files.Count > 0)
        {
            _vm.UpdateArchivePaths(files[0], null);
        }
    }

    private async void OnPickTtpfClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageDialogService.PickFilesAsync(this, $"Select {_vm.AuxResourceLabel}", false,
            (_vm.AuxResourceLabel, ["*"]), ("All files", ["*"]));
        if (files.Count > 0)
        {
            _vm.UpdateArchivePaths(null, files[0]);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
