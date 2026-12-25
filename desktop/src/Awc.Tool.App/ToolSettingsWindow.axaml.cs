using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Awc.Tool.App.ViewModels;
using Awc.UI.Common.Services;

namespace Awc.Tool.App;

public partial class ToolSettingsWindow : Window
{
    private readonly ToolMainViewModel? _vm;
    private readonly DispatcherTimer? _debugTimer;

    public ToolSettingsWindow()
    {
        InitializeComponent();
    }

    public ToolSettingsWindow(ToolMainViewModel vm) : this()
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

    private async void OnPickPluginSettingPathClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginSettingRow row }) return;
        if (row.IsFile)
        {
            var globs = row.Descriptor.FileExtensions?.Select(ext => "*" + ext).ToArray() ?? ["*"];
            var files = await StorageDialogService.PickFilesAsync(this, row.Label, false,
                (row.Label, globs), ("All files", ["*"]));
            if (files.Count > 0) row.TextValue = files[0];
        }
        else
        {
            string? folder = await StorageDialogService.PickFolderAsync(this, row.Label);
            if (!string.IsNullOrEmpty(folder)) row.TextValue = folder;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
