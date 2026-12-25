using Awc.Audio;
using Awc.Core.Games;

namespace Awc.Plugin.Rage;

/// <summary>Build-time plugin for the RAGE ADAT audio containers (GTA V / GTA VI archives).</summary>
public sealed partial class RagePlugin :
    IGamePlugin,
    IGameAudioPlugin,
    IRadioContentProvider,
    IRadioAudioProvider,
    IPackExportProvider,
    ILogoProvider,
    IInteractiveScoreProvider,
    IScoreLiveAudioProvider,
    IScoreStoryProvider,
    IMissionFlowProvider,
    IRawArchiveBrowser,
    INameImportProvider,
    IExportMetadataProvider
{
    public const string Id = "rage";

    public string GameId => Id;
    public string DisplayName => "RAGE AWC (GTA V / GTA VI)";
    public GameCapabilities Capabilities =>
        GameCapabilities.InteractiveScore
        | GameCapabilities.MissionFlow
        | GameCapabilities.RawArchiveBrowser
        | GameCapabilities.LiveRadio
        | GameCapabilities.PackExport
        | GameCapabilities.LogoExtraction
        | GameCapabilities.NameImport
        | GameCapabilities.CustomSidecar
        | GameCapabilities.AuxResourceFile;

    public GameSourceKind SourceKind => GameSourceKind.File;
    public string SourceLabel => "audio.rpf / .awc";
    public IReadOnlyList<string> FileExtensions { get; } = [".rpf", ".awc"];
    public IReadOnlyList<string> GroupingModes { get; } = ["Station", "Container"];
    public IReadOnlyList<string> CreditsLines { get; } =
    [
        "RAGE AWC/RPF9 support built on Albotterin/AWC_from_RPF9_Extractor, with research notes from Leonida (ItsNotRexed) and SixFM (jaylikesbunda).",
    ];

    public bool CanOpen(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string ext = Path.GetExtension(path);
        return FileExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    public IGameDataArchive Open(string path) => new RageArchive(path, useScanCache: true);

    public IGameDataArchive Open(string path, bool useScanCache) => new RageArchive(path, useScanCache);

    public IAwcOpusPacketSource? OpenOpusPackets(IGameDataArchive archive, IAudioEntryHandle handle, bool applyHeadroom = true) =>
        archive is RageArchive rage ? rage.OpenOpusPackets(handle, applyHeadroom) : null;
}
