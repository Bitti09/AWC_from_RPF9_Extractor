using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Awc.UI.Common.Services;

namespace Awc.Tool.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        CrashLogger.Initialize("AWC-Tool");
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var win = new MainWindow();
            if (desktop.Args is { Length: > 0 })
            {
                win.ViewModel.ApplyCommandLineArgs(desktop.Args);
            }
            desktop.MainWindow = win;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
