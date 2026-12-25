using System.Diagnostics;
using System.Text;
using Awc.Core;

namespace Awc.UI.Common.Services;

/// <summary>
/// Cross-platform crash &amp; diagnostic logger writing to &lt;AppData&gt;/AWC-Tool-next/logs/&lt;AppName&gt;.log
/// and maintaining an in-memory ring buffer for the in-app Log tab.
/// </summary>
public static class CrashLogger
{
    private const int MaxBufferedLines = 1000;
    private static readonly Lock Sync = new();
    private static readonly List<string> Buffer = [];
    private static string _logPath = string.Empty;

    public static string LogFilePath => _logPath;
    public static bool VerboseEnabled { get; set; } = true;
    public static event Action<string>? EntryLogged;

    public static void Initialize(string appName)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Awc.Core.Storage.AppPaths.DefaultFolderName,
            "logs");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, $"{appName}.log");

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogError("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
            LogError("TaskScheduler.UnobservedTaskException", e.Exception);
        AwcLog.Sink = msg => LogVerbose($"[AWC] {msg}");

        LogInfo($"=== {appName} started (log: {_logPath}) ===");
    }

    public static void LogInfo(string message) => Write("INFO", message);

    public static void LogVerbose(string message)
    {
        if (VerboseEnabled)
        {
            Write("DEBUG", message);
        }
    }

    public static void LogError(string context, Exception? ex)
    {
        var msg = ex is null ? context : $"{context}:{Environment.NewLine}{ex}";
        Write("ERROR", msg);
    }

    public static IReadOnlyList<string> GetRecentLines()
    {
        lock (Sync)
        {
            return [.. Buffer];
        }
    }

    public static void ClearBuffer()
    {
        lock (Sync)
        {
            Buffer.Clear();
        }
    }

    private static void Write(string level, string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}";
#if DEBUG
        Debug.WriteLine(line);
        try { Console.Error.WriteLine(line); } catch { /* ignore when no stderr */ }
#endif
        lock (Sync)
        {
            Buffer.Add(line);
            if (Buffer.Count > MaxBufferedLines)
            {
                Buffer.RemoveAt(0);
            }

            if (!string.IsNullOrEmpty(_logPath))
            {
                try
                {
                    File.AppendAllText(_logPath, $"[{DateTime.Now:yyyy-MM-ddTHH:mm:ss}] [{level}] {message}{Environment.NewLine}", Encoding.UTF8);
                }
                catch
                {
                    // Never throw from the crash logger.
                }
            }
        }

        EntryLogged?.Invoke(line);
    }
}
