using Avalonia;
using Avalonia.Styling;

namespace Awc.UI.Common.Services;

public static class ThemeService
{
    public static bool IsDark =>
        Application.Current?.RequestedThemeVariant == ThemeVariant.Dark;

    public static void Apply(string themeName)
    {
        if (Application.Current is null) return;
        Application.Current.RequestedThemeVariant = themeName.Equals("Light", StringComparison.OrdinalIgnoreCase)
            ? ThemeVariant.Light
            : ThemeVariant.Dark;
    }

    public static string Toggle()
    {
        string next = IsDark ? "Light" : "Dark";
        Apply(next);
        return next;
    }
}
