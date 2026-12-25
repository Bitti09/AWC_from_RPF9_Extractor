namespace Awc.Core.Games;

/// <summary>
/// One game plugin: identifies its game and opens game data sources through the neutral archive
/// facade. Registered at build time in the app composition root.
/// </summary>
public interface IGamePlugin
{
    /// <summary>Stable game key: "rage" | "warframe".</summary>
    string GameId { get; }

    /// <summary>Display name for a game picker.</summary>
    string DisplayName { get; }

    /// <summary>File extensions the plugin can open, lowercase with leading dot (".rpf", ".awc").</summary>
    IReadOnlyList<string> FileExtensions { get; }

    /// <summary>Whether this plugin can open <paramref name="path"/>.</summary>
    bool CanOpen(string path);

    /// <summary>Opens a game data source through the neutral facade.</summary>
    IGameDataArchive Open(string path);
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

    public static IGamePlugin? FindByGameId(string gameId)
    {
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
}
