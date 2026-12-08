using System.Text;

namespace Awc.WinUI.Common.Services;

/// <summary>
/// Unified crash &amp; diagnostic logger writing to %APPDATA%\AWC-Tool\&lt;AppName&gt;.log.
/// </summary>
public static class CrashLogger
{
    private static readonly Lock Sync = new();
    private static string _logPath = string.Empty;

    public static void Initialize(string appName)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AWC-Tool");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, $"{appName}.log");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogError("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
            LogError("TaskScheduler.UnobservedTaskException", e.Exception);
    }

    public static void LogInfo(string message) => Write("INFO", message);

    public static void LogError(string context, Exception? ex)
    {
        var msg = ex is null ? context : $"{context}:{Environment.NewLine}{ex}";
        Write("ERROR", msg);
    }

    private static void Write(string level, string message)
    {
        if (string.IsNullOrEmpty(_logPath))
        {
            return;
        }

        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-ddTHH:mm:ss}] [{level}] {message}{Environment.NewLine}";
            lock (Sync)
            {
                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Never throw from the crash logger.
        }
    }
}
