namespace Awc.Plugin.Lotus.Package;

/// <summary>
/// Port of <c>lotus-lib/src/package/package_collection.rs</c>: discovers all H/F/B package trios
/// inside a Warframe/Soulframe <c>Cache.Windows</c> directory.
/// </summary>
public sealed class LotusPackageCollection : IDisposable
{
    public static readonly IReadOnlyList<string> LocalizationSuffixes =
    [
        "_en", "_de", "_fr", "_it", "_es", "_ja", "_ko", "_pl", "_pt", "_ru", "_tr", "_uk", "_zh", "_xx",
    ];

    private readonly Dictionary<string, LotusPackage> _packages = new(StringComparer.OrdinalIgnoreCase);

    public string DirectoryPath { get; }
    public bool IsPostEnsmallening { get; }
    public IReadOnlyDictionary<string, LotusPackage> Packages => _packages;

    public LotusPackageCollection(string directory, bool isPostEnsmallening = true)
    {
        DirectoryPath = directory;
        IsPostEnsmallening = isPostEnsmallening;

        foreach (string file in Directory.EnumerateFiles(directory, "H.*.toc"))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.Length < 7) continue; // Shortest: "H.1.toc"
            string pkgName = fileName[2..^4];
            _packages[pkgName] = new LotusPackage(directory, pkgName, isPostEnsmallening);
        }
    }

    public static bool IsLocalizedPackage(string packageName) =>
        LocalizationSuffixes.Any(s => packageName.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    public static string GetBasePackageName(string packageName)
    {
        foreach (string suffix in LocalizationSuffixes)
        {
            if (packageName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return packageName[..^suffix.Length];
            }
        }
        return packageName;
    }

    public IReadOnlyList<KeyValuePair<string, LotusPackage>> GetLocalizationVariants(string baseName)
    {
        var list = new List<KeyValuePair<string, LotusPackage>>();
        if (_packages.TryGetValue(baseName, out var main))
        {
            list.Add(new(baseName, main));
        }

        foreach (string suffix in LocalizationSuffixes)
        {
            string key = baseName + suffix;
            if (_packages.TryGetValue(key, out var variant))
            {
                list.Add(new(key, variant));
            }
        }

        return list;
    }

    public void Dispose()
    {
        foreach (var pkg in _packages.Values)
        {
            pkg.Dispose();
        }
        _packages.Clear();
    }
}
