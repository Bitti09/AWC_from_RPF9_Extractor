using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Awc.UI.Common.Services;

/// <summary>
/// Cross-platform helper for opening folders or URLs in the user's native shell/browser.
/// </summary>
public static class PlatformLauncher
{
    public static void OpenPathOrUrl(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                Process.Start("open", target);
            }
            else
            {
                Process.Start("xdg-open", target);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.LogError($"PlatformLauncher.OpenPathOrUrl({target})", ex);
        }
    }
}
