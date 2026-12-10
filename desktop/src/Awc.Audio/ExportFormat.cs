namespace Awc.Audio;

/// <summary>Output formats for audio export (mirrors the Python tool's format combobox).</summary>
public enum ExportFormat
{
    /// <summary>Original Opus packets 1:1 into an Ogg Opus file (no re-encode).</summary>
    Opus,

    /// <summary>PCM16 WAV decoded natively (no FFmpeg needed).</summary>
    Wav,

    /// <summary>FLAC via FFmpeg (lossless).</summary>
    Flac,

    /// <summary>MP3 320 kbit/s via FFmpeg.</summary>
    Mp3,

    /// <summary>Audacity layout: .lof + WAV stems (stream export writes raw/ + .lof).</summary>
    AudacityLof,
}
