namespace Awc.Core.Games;

/// <summary>Game-neutral audio codec family. Plugins map their own container tags onto these values.</summary>
public enum AudioCodec
{
    Unknown,
    Pcm16,
    PcmFloat32,
    Opus,
    Xma2,
    Mpeg,
    Vorbis,
    ImaAdpcm,
    MsAdpcm,
    Xwma,
    Atrac9,
    Dsp,
}

/// <summary>Loop and play region of one audio entry, in sample frames at the entry's rate.</summary>
public readonly record struct AudioLoopInfo(
    uint LoopPoint,
    ushort LoopBegin,
    ushort LoopEnd,
    byte PlayBegin,
    ushort PlayEnd);

/// <summary>A marker record of an audio entry (game plugins map their own hashes/names into it).</summary>
public record AudioMarker(uint NameHash, string? Name, float Value, uint SampleOffset);

/// <summary>A track cue of an audio entry.</summary>
public record AudioCue(double Seconds, int TrackId);

/// <summary>A kept raw chunk payload of an audio entry.</summary>
public record AudioRawChunk(byte Type, byte[] Data);

/// <summary>Paired region markers (start sample, end sample) in the entry's sample rate.</summary>
public readonly record struct AudioRegion(uint StartSample, uint EndSample);

/// <summary>
/// The game-neutral facts the shared metadata layer (tags, ReplayGain, WAV <c>smpl</c> chunks)
/// and base UI read from one audio entry. Numbers keep the container's own units: samples at the
/// entry's rate, headroom in signed centibels (gain = -headroom/100 dB), peak as the raw u32 bit
/// pattern read as an IEEE float amplitude.
/// </summary>
public interface IAudioEntry
{
    /// <summary>Stable name inside the game's data: RAGE stream id, Warframe node path.</summary>
    string Name { get; }

    /// <summary>Container-level numeric id (RAGE stream id); 0 when the game has none.</summary>
    uint Id { get; }

    /// <summary>Neutral codec family of the entry.</summary>
    AudioCodec Codec { get; }

    /// <summary>Human-readable codec name ("Opus", "PCM", "XMA2", …).</summary>
    string CodecName { get; }

    /// <summary>Sample rate in Hz.</summary>
    int SampleRate { get; }

    /// <summary>Output channel count.</summary>
    int Channels { get; }

    /// <summary>Sample frames declared by the container header (0 when unknown).</summary>
    uint HeaderSamples { get; }

    /// <summary>Loudness headroom in signed centibels; 0 when the container carries none.</summary>
    short Headroom { get; }

    /// <summary>Raw peak value of the entry's peak source, or null when absent.</summary>
    uint? Peak { get; }

    /// <summary>Estimated duration in seconds from the container header.</summary>
    double EstimatedSeconds { get; }

    /// <summary>Kept raw chunks of the entry (0x36 peak fallback, …); empty when none are kept.</summary>
    IReadOnlyList<AudioRawChunk> RawChunks { get; }

    /// <summary>Loop and play region, all zeroes when the entry has no loop.</summary>
    AudioLoopInfo Loop { get; }

    /// <summary>Neutral grouping path (RAGE station/container, Warframe TOC folder).</summary>
    string GroupPath => string.Empty;

    /// <summary>Optional display title (null when unknown).</summary>
    string? Title => null;

    /// <summary>Optional display artist (null when unknown).</summary>
    string? Artist => null;

    /// <summary>Optional album/collection name (null when unknown).</summary>
    string? Album => null;

    /// <summary>Optional layout metadata required for wrapping PCM/MS-ADPCM/xWMA payloads.</summary>
    AudioStreamFormat StreamFormat => default;

    /// <summary>True when decompressing this entry requires a user-provided Oodle library that is not loaded.</summary>
    bool RequiresOodle => false;
}

/// <summary>
/// One audio entry (or one channel of a multi-channel parent) of a game archive as the consumer
/// sees it: the entry's facts plus where its data sits. <see cref="Channel"/> is the 0-based
/// channel index within a multi-channel parent; 0 for single-channel entries.
/// </summary>
public interface IAudioEntryHandle
{
    /// <summary>The game-neutral audio facts of this entry (of the parent for channel handles).</summary>
    IAudioEntry Entry { get; }

    /// <summary>0-based channel index within a multi-channel parent; 0 for single-channel entries.</summary>
    int Channel { get; }

    /// <summary>Container path (RAGE file, Warframe cache pair) or another origin description.</summary>
    string Source { get; }

    /// <summary>Byte offset of the entry's data inside <see cref="Source"/>, when known; else 0.</summary>
    long BaseOffset { get; }

    /// <summary>Container kind: "music", "bank", "cache", …</summary>
    string Kind { get; }

    /// <summary>Actual payload byte size inside the container when known; 0 if unknown.</summary>
    long PayloadSize => 0;
}

/// <summary>
/// The multi-game facade: enumerate the audio of one opened game data source and open its raw
/// audio data, so UI and export code never sees game container types.
/// </summary>
public interface IGameDataArchive : IDisposable
{
    /// <summary>Game key: "rage" | "warframe" | …</summary>
    string GameId { get; }

    /// <summary>Every audio entry of the source; containers are probed, unusable ones are skipped.</summary>
    IEnumerable<IAudioEntryHandle> EnumerateAudio(
        Action<double, string>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Raw audio data of one entry as a seekable read stream (PCM samples, or the codec's framed
    /// payload as stored). Callers dispose the stream. Prefer sliced/bounded streams for large files.
    /// </summary>
    Stream OpenAudio(IAudioEntryHandle handle);

    /// <summary>Optional game-specific rows rendered in the neutral info drawer.</summary>
    IReadOnlyList<AudioInfoRow> GetInfoRows(IAudioEntryHandle handle) => [];

    /// <summary>Optional markers rendered on the waveform timeline.</summary>
    IReadOnlyList<AudioMarker> GetMarkers(IAudioEntryHandle handle) => [];
}
