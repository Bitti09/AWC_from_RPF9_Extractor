namespace Awc.Core.Games;

/// <summary>
/// One game plugin: identifies its game, declares UI/engine capabilities, and opens game data
/// sources through the neutral archive facade. Registered at build time in the composition root.
/// </summary>
public interface IGamePlugin
{
    /// <summary>Stable game key: "rage" | "warframe" | …</summary>
    string GameId { get; }

    /// <summary>Display name for a game picker.</summary>
    string DisplayName { get; }

    /// <summary>Optional capabilities activated in the base UI when declared.</summary>
    GameCapabilities Capabilities => GameCapabilities.None;

    /// <summary>Whether this plugin opens files, directories, or both.</summary>
    GameSourceKind SourceKind => GameSourceKind.File;

    /// <summary>Short label for the primary game source (e.g. "audio.rpf / .awc", "Cache.Windows").</summary>
    string SourceLabel => DisplayName;

    /// <summary>File extensions the plugin can open, lowercase with leading dot (".rpf", ".awc").</summary>
    IReadOnlyList<string> FileExtensions { get; }

    /// <summary>Credits lines shown in the neutral Version/Credits dialog.</summary>
    IReadOnlyList<string> CreditsLines => [];

    /// <summary>Grouping modes offered by the Audio Browser tab (e.g. ["Folder", "Container"]).</summary>
    IReadOnlyList<string> GroupingModes => ["Group"];

    /// <summary>Whether this plugin can open <paramref name="path"/> (file or directory).</summary>
    bool CanOpen(string path);

    /// <summary>Opens a game data source through the neutral facade.</summary>
    IGameDataArchive Open(string path);

    /// <summary>Opens a game data source honoring the caller's scan-cache preference when supported.</summary>
    IGameDataArchive Open(string path, bool useScanCache) => Open(path);
}

public static class GamePluginExtensions
{
    public static bool HasCapability(this IGamePlugin? plugin, GameCapabilities capability) =>
        plugin is not null && (plugin.Capabilities & capability) == capability;
}

/// <summary>Build-time registry of the game plugins linked into an app.</summary>
public static class GameRegistry
{
    private static readonly Lock Sync = new();
    private static readonly List<IGamePlugin> Registered = [];

    public static void Register(IGamePlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        lock (Sync)
        {
            if (Registered.Any(p => string.Equals(p.GameId, plugin.GameId, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            Registered.Add(plugin);
        }
    }

    public static IReadOnlyList<IGamePlugin> Plugins
    {
        get
        {
            lock (Sync)
            {
                return Registered.ToArray();
            }
        }
    }

    public static IGamePlugin? FindByGameId(string? gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return null;
        }

        lock (Sync)
        {
            return Registered.FirstOrDefault(p => string.Equals(p.GameId, gameId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public static IGamePlugin? FindForPath(string path)
    {
        lock (Sync)
        {
            return Registered.FirstOrDefault(p => p.CanOpen(path));
        }
    }

    public static IReadOnlyList<IGamePlugin> FindAllForPath(string path)
    {
        lock (Sync)
        {
            return Registered.Where(p => p.CanOpen(path)).ToArray();
        }
    }

    public static IReadOnlyList<IGamePlugin> FindWithCapability(GameCapabilities capability)
    {
        lock (Sync)
        {
            return Registered.Where(p => p.HasCapability(capability)).ToArray();
        }
    }

    public static IReadOnlyList<string> GetCombinedFileExtensions()
    {
        lock (Sync)
        {
            return Registered
                .SelectMany(p => p.FileExtensions)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>Removes a plugin by ID (primarily for isolated unit tests).</summary>
    public static void ClearForTests()
    {
        lock (Sync)
        {
            Registered.Clear();
        }
    }
}
