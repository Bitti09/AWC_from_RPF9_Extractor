using System.Globalization;

namespace Awc.Audio;

/// <summary>
/// Exact port of <c>awc_tool.py::_split_mix</c>: cuts an exported station mix at its 0xBD track markers
/// (FFmpeg stream copy, no re-encode) into <c>"<stem> (tracks)/NN <label><ext>"</c> with
/// <c>title</c> and <c>track=N/M</c> metadata on each cut. FFmpeg is used here for cutting only — playback stays native.
/// </summary>
public static class ExportHelpers
{
    private const string BadFileNameChars = "<>:\"/\\|?*";

    /// <summary>Python <c>names.safe_filename</c>: <c><>:"/\|?*</c> and control chars become <c>_</c>.</summary>
    public static string SafeFileName(string? s, string fallback = "track")
    {
        if (string.IsNullOrEmpty(s)) return fallback;

        string cleaned = new string(s.Select(c => BadFileNameChars.Contains(c) || c < 32 ? '_' : c).ToArray()).Trim(' ', '.');
        return cleaned.Length > 120 ? cleaned[..120] : (string.IsNullOrEmpty(cleaned) ? fallback : cleaned);
    }

    /// <summary>Python <c>awc_score._safe_stem</c>: <see cref="SafeFileName"/> capped at 60 chars.</summary>
    public static string SafeStem(string? name)
    {
        string s = SafeFileName(name, "STEM");
        return s.Length > 60 ? s[..60] : s;
    }

    /// <summary>
    /// Splits <paramref name="mixPath"/> at the cue markers (seconds + label per marker), writing one
    /// stream-copied file per marker. Returns the written file paths in cue order.
    /// </summary>
    public static async Task<List<string>> SplitMixAtMarkersAsync(
        string ffmpeg,
        string mixPath,
        IReadOnlyList<(double Seconds, string Label)> cues,
        CancellationToken cancellationToken = default)
    {
        if (cues.Count == 0) return [];

        string folder = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(mixPath))!,
            Path.GetFileNameWithoutExtension(mixPath) + " (tracks)");
        Directory.CreateDirectory(folder);

        string ext = Path.GetExtension(mixPath);
        int n = cues.Count;
        var written = new List<string>(n);
        for (int k = 0; k < n; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double t = cues[k].Seconds;
            string label = cues[k].Label;
            string dst = Path.Combine(folder, $"{k + 1:D2} {SafeFileName(label)}{ext}");

            var args = new List<string>
            {
                "-y", "-v", "error",
                "-ss", t.ToString("0.000", CultureInfo.InvariantCulture),
                "-i", mixPath,
            };
            if (k + 1 < n)
            {
                double len = Math.Max(0.1, cues[k + 1].Seconds - t);
                args.Add("-t");
                args.Add(len.ToString("0.000", CultureInfo.InvariantCulture));
            }
            args.Add("-c");
            args.Add("copy");
            args.Add("-metadata");
            args.Add($"title={label}");
            args.Add("-metadata");
            args.Add($"track={k + 1}/{n}");
            args.Add(dst);

            await FfmpegLocator.RunFfmpegAsync(ffmpeg, args, cancellationToken).ConfigureAwait(false);
            written.Add(dst);
        }

        return written;
    }
}