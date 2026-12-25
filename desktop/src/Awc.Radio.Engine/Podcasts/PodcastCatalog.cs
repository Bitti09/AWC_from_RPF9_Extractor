using Awc.Core.Games;
using Awc.Plugin.Rage.GameData;
using Awc.Core.Storage;

namespace Awc.Radio.Engine.Podcasts;

/// <summary>
/// Port of <c>radio/awc_radio_podcasts.py</c>: tracks podcast episode playback,
/// -15 s / +30 s jumps, 15 s end-zone heard detection, last episode per show,
/// and persistent resume positions in <c>radio-settings.json</c>.
/// </summary>
public sealed class PodcastPositionStore
{
    public const double JumpBackSeconds = -15.0;
    public const double JumpForwardSeconds = 30.0;
    public const double EndZoneSeconds = 15.0;

    private readonly Dictionary<string, double> _positions;
    private readonly HashSet<string> _heard;
    private readonly Dictionary<string, string> _lastByShow;

    public PodcastPositionStore(
        Dictionary<string, double>? initialPositions = null,
        IEnumerable<string>? initialHeard = null,
        Dictionary<string, string>? initialLastByShow = null)
    {
        _positions = initialPositions is null
            ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, double>(initialPositions, StringComparer.OrdinalIgnoreCase);
        _heard = initialHeard is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(initialHeard, StringComparer.OrdinalIgnoreCase);
        _lastByShow = initialLastByShow is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(initialLastByShow, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsHeard(RadioTrackEntry episode) => _heard.Contains(episode.Key);

    public double GetResumePosition(RadioTrackEntry episode)
    {
        if (!_positions.TryGetValue(episode.Key, out double pos))
        {
            return 0.0;
        }

        // If within EndZoneSeconds (15s) of the end, restart from beginning
        if (episode.DurationSeconds > EndZoneSeconds && pos >= episode.DurationSeconds - EndZoneSeconds)
        {
            return 0.0;
        }

        return Math.Clamp(pos, 0.0, Math.Max(0.0, episode.DurationSeconds));
    }

    public void SetPosition(RadioTrackEntry episode, double seconds, string? showName = null)
    {
        double clamped = Math.Clamp(seconds, 0.0, Math.Max(0.0, episode.DurationSeconds));
        if (episode.DurationSeconds > EndZoneSeconds && clamped >= episode.DurationSeconds - EndZoneSeconds)
        {
            _heard.Add(episode.Key);
            _positions.Remove(episode.Key);
        }
        else if (clamped >= 3.0)
        {
            _positions[episode.Key] = clamped;
            _heard.Remove(episode.Key);
        }

        if (!string.IsNullOrWhiteSpace(showName))
        {
            _lastByShow[showName] = episode.Key;
        }
    }

    public void MarkHeard(RadioTrackEntry episode, string? showName = null)
    {
        _heard.Add(episode.Key);
        _positions.Remove(episode.Key);
        if (!string.IsNullOrWhiteSpace(showName))
        {
            _lastByShow[showName] = episode.Key;
        }
    }

    public RadioTrackEntry? PickResumeEpisode(PodcastDefinition show)
    {
        if (show.Episodes.Count == 0) return null;
        if (_lastByShow.TryGetValue(show.Name, out string? lastKey))
        {
            int idx = show.Episodes.FindIndex(e => e.Key.Equals(lastKey, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                if (!_heard.Contains(show.Episodes[idx].Key)) return show.Episodes[idx];
                if (idx + 1 < show.Episodes.Count) return show.Episodes[idx + 1];
            }
        }
        return show.Episodes.FirstOrDefault(e => !_heard.Contains(e.Key)) ?? show.Episodes[0];
    }

    public string FormatEpisodeStatus(RadioTrackEntry episode)
    {
        if (_heard.Contains(episode.Key)) return "heard";
        double pos = GetResumePosition(episode);
        if (pos >= 3.0)
        {
            int s = (int)Math.Round(pos);
            return $"continue at {s / 60}:{s % 60:D2}";
        }
        return string.Empty;
    }

    public static double ClampJump(double currentSeconds, double deltaSeconds, double durationSeconds) =>
        Math.Clamp(currentSeconds + deltaSeconds, 0.0, Math.Max(0.0, durationSeconds));

    public void SaveTo(RadioSettingsDto settings, AppPaths? paths = null)
    {
        settings.PodcastPositions = new Dictionary<string, double>(_positions, StringComparer.OrdinalIgnoreCase);
        settings.PodcastHeard = new HashSet<string>(_heard, StringComparer.OrdinalIgnoreCase);
        settings.PodcastLastEpisode = new Dictionary<string, string>(_lastByShow, StringComparer.OrdinalIgnoreCase);
        NextJson.Save((paths ?? AppPaths.Default).RadioSettingsFile, settings);
    }
}
