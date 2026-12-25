using Awc.Core.Games;

namespace Awc.Plugin.Rage;

/// <summary>Build-time plugin for the RAGE ADAT audio containers (GTA V / GTA VI archives).</summary>
public sealed class RagePlugin : IGamePlugin
{
    public string GameId => "rage";
    public string DisplayName => "RAGE AWC (GTA V / GTA VI)";
    public IReadOnlyList<string> FileExtensions { get; } = [".rpf", ".awc"];

    public bool CanOpen(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string ext = Path.GetExtension(path);
        return FileExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    public IGameDataArchive Open(string path) => new RageArchive(path);
}
