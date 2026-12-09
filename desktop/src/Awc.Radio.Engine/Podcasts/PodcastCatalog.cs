using Awc.Core.GameData;
using Awc.Core.Storage;

namespace Awc.Radio.Engine.Podcasts;

/// <summary>
/// Port of <c>radio/awc_radio_podcasts.py</c>: tracks podcast episode playback,
/// -15 s / +30 s jumps, and persistent resume positions in <c>radio-settings.json</c>.
/// </summary>
public sealed class PodcastPositionStore
{
    public const double JumpBackSeconds = -15.0;
    public const double JumpForwardSeconds = 30.0;

    private readonly Dictionary<string, double> _positions;

    public PodcastPositionStore(Dictionary<string, double>? initial = null)
    {
        _positions = initial is null
            ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, double>(initial, StringComparer.OrdinalIgnoreCase);
    }

    public double GetResumePosition(RadioTrackEntry episode)
    {
        if (!_positions.TryGetValue(episode.Key, out double pos))
        {
            return 0.0;
        }

        // If within 5 seconds of the end, restart from beginning
        if (episode.DurationSeconds > 10.0 && pos >= episode.DurationSeconds - 5.0)
        {
            return 0.0;
        }

        return Math.Clamp(pos, 0.0, Math.Max(0.0, episode.DurationSeconds));
    }

    public void SetPosition(RadioTrackEntry episode, double seconds)
    {
        _positions[episode.Key] = Math.Clamp(seconds, 0.0, Math.Max(0.0, episode.DurationSeconds));
    }

    public static double ClampJump(double currentSeconds, double deltaSeconds, double durationSeconds) =>
        Math.Clamp(currentSeconds + deltaSeconds, 0.0, Math.Max(0.0, durationSeconds));

    public void SaveTo(RadioSettingsDto settings, AppPaths? paths = null)
    {
        settings.PodcastPositions = new Dictionary<string, double>(_positions, StringComparer.OrdinalIgnoreCase);
        NextJson.Save((paths ?? AppPaths.Default).RadioSettingsFile, settings);
    }
}
