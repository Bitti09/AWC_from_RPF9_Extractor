using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Awc.Tool.App.ViewModels;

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

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
