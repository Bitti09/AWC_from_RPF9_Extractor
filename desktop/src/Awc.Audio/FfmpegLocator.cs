using System.Diagnostics;

namespace Awc.Audio;

/// <summary>
/// Finds <c>ffmpeg</c> (next to the app, then on <c>PATH</c>) and runs conversions through it.
/// Port of the Python tool's <c>find_tool</c> + ffmpeg call sites: FLAC / MP3 encodes are delegated to
/// FFmpeg, everything else (Opus passthrough, WAV) is done natively and never needs it.
/// </summary>
public static class FfmpegLocator
{
    /// <summary>Full path of the ffmpeg executable, or <c>null</c> when it cannot be found.</summary>
    public static string? FindFfmpeg()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "ffmpeg.exe", "ffmpeg" } : new[] { "ffmpeg" };

        foreach (var name in names)
        {
            try
            {
                var local = Path.Combine(AppContext.BaseDirectory, name);
                if (File.Exists(local)) return local;
            }
            catch (ArgumentException)
            {
                // unusual base directory: fall through to PATH
            }
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException)
                {
                    // malformed PATH entry: skip
                }
            }
        }

        return null;
    }

    /// <summary>One chapter marker embedded through FFmpeg's FFMETADATA format (<c>awc_mission.py</c> chaptered mixes).</summary>
    public sealed record FfmpegChapter(double StartSeconds, double EndSeconds, string Title);

    /// <summary>
    /// Converts <paramref name="src"/> into <paramref name="dst"/> in the given format,
    /// embedding the supplied metadata tags (and optionally a cover image for FLAC/MP3).
    /// </summary>
    /// <param name="ffmpeg">Path to ffmpeg from <see cref="FindFfmpeg"/>.</param>
    /// <param name="src">Input audio file (WAV or Ogg Opus).</param>
    /// <param name="dst">Output file; overwritten when present.</param>
    /// <param name="fmt">Target format; <see cref="ExportFormat.Opus"/> copies the stream untouched.</param>
    /// <param name="tags">Metadata to embed (title, artist, album, …).</param>
    /// <param name="coverArtPath">Optional PNG/JPEG cover art, embedded as attached picture (FLAC/MP3).</param>
    /// <param name="chapters">Optional chapter markers (not for <see cref="ExportFormat.Wav"/>).</param>
    /// <param name="cancellationToken">Cancels the conversion and kills the process.</param>
    public static async Task ConvertWithFfmpegAsync(
        string ffmpeg,
        string src,
        string dst,
        ExportFormat fmt,
        IReadOnlyDictionary<string, string>? tags = null,
        string? coverArtPath = null,
        IReadOnlyList<FfmpegChapter>? chapters = null,
        CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", src };

        bool embedCover = coverArtPath is not null && File.Exists(coverArtPath)
                          && fmt is ExportFormat.Flac or ExportFormat.Mp3;
        if (embedCover)
        {
            args.Add("-i");
            args.Add(coverArtPath!);
        }

        string? metaFile = null;
        int metaIndex = -1;
        if (chapters is { Count: > 0 } && fmt is not ExportFormat.Wav)
        {
            metaFile = Path.Combine(Path.GetTempPath(), $"awc_ffmeta_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(metaFile, BuildFfMetadata(tags, chapters), cancellationToken).ConfigureAwait(false);
            metaIndex = embedCover ? 2 : 1;
            args.Add("-i");
            args.Add(metaFile);
        }

        switch (fmt)
        {
            case ExportFormat.Opus:
                args.AddRange(["-c:a", "copy"]);
                break;
            case ExportFormat.Flac:
                // 24-bit FLAC from the float pipeline (FLAC itself has no float samples).
                args.AddRange(["-c:a", "flac", "-sample_fmt", "s32", "-bits_per_raw_sample", "24"]);
                break;
            case ExportFormat.Mp3:
                args.AddRange(["-c:a", "libmp3lame", "-b:a", "320k", "-q:a", "0"]);
                break;
            default: // Wav / AudacityLof: 32-bit float, matching the native writer
                args.AddRange(["-c:a", "pcm_f32le"]);
                break;
        }

        if (embedCover)
        {
            // Python awc_tool._ffmpeg_convert: station logo as attached cover picture (FLAC / MP3).
            args.AddRange(["-map", "0:a", "-map", "1:v", "-c:v", "copy", "-disposition:v", "attached_pic"]);
        }

        if (fmt == ExportFormat.Mp3 || dst.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            // Always use ID3v2.3 for MP3 so TXXX (REPLAYGAIN_*, AWC_*) and cover art work reliably.
            args.Add("-id3v2_version");
            args.Add("3");
        }

        if (metaIndex >= 0)
        {
            args.Add("-map_metadata");
            args.Add(metaIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
            args.Add("-map_chapters");
            args.Add(metaIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (tags is not null && metaIndex < 0)
        {
            foreach (var (key, value) in tags)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) continue;
                args.Add("-metadata");
                args.Add($"{key}={value}");
            }
        }

        args.Add(dst);

        try
        {
            await RunFfmpegAsync(ffmpeg, args, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (metaFile is not null)
            {
                try { File.Delete(metaFile); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// FFMETADATA1 text with the tags and the chapter list (<c>awc_mission.py::save_mix</c>):
    /// <c>[CHAPTER] / TIMEBASE=1/1000 / START / END / title</c>, one chapter per item.
    /// </summary>
    public static string BuildFfMetadata(
        IReadOnlyDictionary<string, string>? tags,
        IReadOnlyList<FfmpegChapter> chapters)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(";FFMETADATA1\n");
        if (tags is not null)
        {
            foreach (var (key, value) in tags)
            {
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) continue;
                sb.Append(key).Append('=').Append(EscapeFfMetadata(value)).Append('\n');
            }
        }

        foreach (var ch in chapters)
        {
            long startMs = (long)Math.Round(Math.Max(0.0, ch.StartSeconds) * 1000.0);
            long endMs = (long)Math.Round(Math.Max(0.0, ch.EndSeconds) * 1000.0);
            if (endMs <= startMs) continue;
            sb.Append("[CHAPTER]\nTIMEBASE=1/1000\nSTART=").Append(startMs)
                .Append("\nEND=").Append(endMs)
                .Append("\ntitle=").Append(EscapeFfMetadata(ch.Title)).Append('\n');
        }

        return sb.ToString();
    }

    private static string EscapeFfMetadata(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("=", "\\=", StringComparison.Ordinal)
             .Replace(";", "\\;", StringComparison.Ordinal)
             .Replace("#", "\\#", StringComparison.Ordinal)
             .Replace("\n", " ", StringComparison.Ordinal)
             .Replace("\r", " ", StringComparison.Ordinal);

    /// <summary>Runs ffmpeg with raw arguments, throwing on a non-zero exit (cancellation kills it).</summary>
    public static async Task RunFfmpegAsync(string ffmpeg, IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }

        string stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg exited with code {proc.ExitCode}: {stderr.Trim()}".TrimEnd(':'));
        }
    }

    }
