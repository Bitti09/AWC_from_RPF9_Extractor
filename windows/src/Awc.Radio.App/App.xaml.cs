using Awc.WinUI.Common.Services;
using Microsoft.UI.Xaml;

namespace Awc.Radio.App;

public partial class App : Application
{
    private Window? _mainWindow;

    public App()
    {
        CrashLogger.Initialize("AWC-Radio");
        InitializeComponent();
        UnhandledException += (_, e) => CrashLogger.LogError("WinUI.UnhandledException", e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _mainWindow = new MainWindow();
        _mainWindow.Activate();
    }
}
