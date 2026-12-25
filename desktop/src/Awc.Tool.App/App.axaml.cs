using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Awc.Core.Games;
using Awc.Plugin.Rage;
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
        CrashLogger.Initialize("GameAudioTool");
        GameRegistry.Register(new RagePlugin());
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
