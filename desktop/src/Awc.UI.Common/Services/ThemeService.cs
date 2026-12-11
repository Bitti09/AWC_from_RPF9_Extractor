using Avalonia;
using Avalonia.Styling;

namespace Awc.UI.Common.Services;

public static class ThemeService
{
    public static string CurrentMode { get; private set; } = "Dark";

    public static bool IsDark =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Dark
        || Application.Current?.RequestedThemeVariant == ThemeVariant.Dark;

    public static void Apply(string themeName)
    {
        if (Application.Current is null) return;
        if (themeName.Equals("Light", StringComparison.OrdinalIgnoreCase))
        {
            CurrentMode = "Light";
            Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        }
        else if (themeName.Equals("System", StringComparison.OrdinalIgnoreCase))
        {
            CurrentMode = "System";
            Application.Current.RequestedThemeVariant = ThemeVariant.Default;
        }
        else
        {
            CurrentMode = "Dark";
            Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
        }
    }

    public static string Toggle()
    {
        string next = CurrentMode switch
        {
            "Dark" => "Light",
            "Light" => "System",
            _ => "Dark",
        };
        Apply(next);
        return next;
    }
}
