namespace Awc.Core;

/// <summary>
/// Tiny process-wide log sink for the AWC readers (heuristic fallbacks, skipped chunks, unusual
/// header shapes). The apps attach their log pane / crash logger; tests and library use run silent.
/// </summary>
public static class AwcLog
{
    /// <summary>Set by the host app to receive informational lines.</summary>
    public static Action<string>? Sink { get; set; }

    public static void Info(string message)
    {
        try
        {
            Sink?.Invoke(message);
        }
        catch
        {
            // A broken sink must never break parsing.
        }
    }
}
