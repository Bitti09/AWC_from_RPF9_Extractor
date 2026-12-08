namespace Awc.Audio;

/// <summary>
/// Configuration for the native 32-bit float WASAPI + Opus playback pipeline.
/// FFmpeg is only used externally for optional format conversion (MP3/FLAC).
/// </summary>
public sealed record AudioPipelineConfig(
    int SampleRate = 48_000,
    int Channels = 2,
    int LatencyMilliseconds = 60);
