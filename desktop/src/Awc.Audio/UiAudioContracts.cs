using Awc.Core.Games;
using SoundFlow.Interfaces;

namespace Awc.Audio;

public enum ScoreSwitchTiming
{
    NextBar,
    NextBeat,
    Now,
}

public sealed class LiveStem
{
    private float _gain = 1f;
    private float _pan;
    private float _depth;
    private bool _muted;
    private bool _soloed;

    public string Name { get; }
    public string Group { get; set; } = string.Empty;
    public LiveStem(string name) => Name = name;

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 0f, 4f));
    }

    public float Pan
    {
        get => Volatile.Read(ref _pan);
        set => Volatile.Write(ref _pan, Math.Clamp(value, -1f, 1f));
    }

    public float Depth
    {
        get => Volatile.Read(ref _depth);
        set => Volatile.Write(ref _depth, Math.Clamp(value, 0.0f, 1.0f));
    }

    public bool Muted
    {
        get => Volatile.Read(ref _muted);
        set => Volatile.Write(ref _muted, value);
    }

    public bool Soloed
    {
        get => Volatile.Read(ref _soloed);
        set => Volatile.Write(ref _soloed, value);
    }

    public override string ToString() => Name;
}

public sealed record LiveVoice(string Stem, long PosFrames, long LengthFrames, bool Loops, bool Fading);

public sealed class LiveMoment
{
    public int PartIndex { get; init; } = -1;
    public double Seconds { get; init; }
    public double PartSeconds { get; init; }
    public IReadOnlyList<LiveVoice> Voices { get; init; } = [];
    public IReadOnlyDictionary<string, float> Peaks { get; init; } = new Dictionary<string, float>();
    public float MasterPeak { get; init; }
    public float PeakLeft { get; init; }
    public float PeakRight { get; init; }
    public float[] ChannelPeaks { get; init; } = [];
}

/// <summary>Game-neutral interface for interactive multi-stem live score playback.</summary>
public interface IScoreLiveMixer : ISoundDataProvider
{
    IReadOnlyList<ScorePart> Parts { get; }
    IReadOnlyDictionary<string, LiveStem> Stems { get; }
    int PartIndex { get; }
    bool FollowSections { get; set; }
    bool LoopPiece { get; set; }
    float Master { get; set; }
    int Channels { get; }
    int ChannelMask { get; }
    void Prepare(int partIndex, CancellationToken ct = default);
    void Change(int partIndex, ScoreSwitchTiming timing);
    void ChangeOnGrid(int partIndex, int cycle, int at);
    void Hit(ScoreClip clip);
    void Jump(double seconds);
    bool HasPlayed(uint handle);
    int NextPartIndex(int index);
    LiveMoment Peek();
}

/// <summary>Audio-layer companion for <see cref="IInteractiveScoreProvider"/>.</summary>
public interface IScoreLiveAudioProvider
{
    int DefaultSampleRate => AudioPipelineConfig.DefaultSampleRate;
    object? LoadAutomation(string archivePath);
    IScoreLiveMixer CreateLiveMixer(string archivePath, ScorePiece piece, bool flatHeadroom, int channels = 2, bool sequentialParts = true, object? automation = null);
    ISoundDataProvider CreateTimelineProvider(
        string archivePath,
        ScorePiece piece,
        bool flatHeadroom,
        object? automation = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Audio-layer companion for <see cref="IRadioContentProvider"/>.</summary>
public interface IRadioAudioProvider
{
    (ISoundDataProvider Provider, short Headroom) CreateTrackProvider(string sourcePath, RadioTrackEntry track, bool applyHeadroom);
    short ReadTrackHeadroom(string sourcePath, RadioTrackEntry track);
    ISoundDataProvider? CreateBedProvider(string sourcePath, RadioTrackEntry bed, bool applyHeadroom);
    ISoundDataProvider? CreateSpeechProvider(string sourcePath, DjSpeechClip clip, bool applyHeadroom);
}

/// <summary>Audio-layer helper letting base Tool export/play rich game-specific archives without referencing plugins.</summary>
public interface IToolAudioBridge
{
    string SilenceToken { get; }
    string GroupDisplayName(string groupKey);
    IReadOnlyList<BranchPreset> BranchesForSubgroup(string subgroup, IReadOnlyList<ScorePiece> pieces, MissionScanResult? missionCache);
    IReadOnlyList<BranchPreset> SuggestBranches(IReadOnlyList<ScorePiece> pieces);
    byte[]? BuildExportExtraChunks(IGameDataArchive archive, IAudioEntryHandle handle, bool includeCues, bool includeLoops);
    Dictionary<string, string> BuildExportTags(IGameDataArchive archive, IAudioEntryHandle handle, string? groupOverride, int trackNumber);
    void WriteExportSidecar(IGameDataArchive archive, IAudioEntryHandle handle, string sidecarPath, IReadOnlyDictionary<string, string> tags, string fileName);
    double WriteBestFormat(
        IGameDataArchive archive,
        IAudioEntryHandle handle,
        string outputPath,
        ExportFormat format,
        IReadOnlyDictionary<string, string> tags,
        bool applyHeadroom,
        string? ffmpegPath,
        CancellationToken cancellationToken);
}
