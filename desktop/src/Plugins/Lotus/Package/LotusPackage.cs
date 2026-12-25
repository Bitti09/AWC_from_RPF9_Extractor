namespace Awc.Plugin.Lotus.Package;

/// <summary>A Lotus package grouping its H (headers), F (files/assets), and B (binary) cache pairs.</summary>
public sealed class LotusPackage : IDisposable
{
    public string DirectoryPath { get; }
    public string Name { get; }
    public bool IsPostEnsmallening { get; }

    public CachePairReader? H { get; }
    public CachePairReader? F { get; }
    public CachePairReader? B { get; }

    public LotusPackage(string directory, string name, bool isPostEnsmallening = true)
    {
        DirectoryPath = directory;
        Name = name;
        IsPostEnsmallening = isPostEnsmallening;
        H = OpenPair(directory, name, PackageType.H, isPostEnsmallening);
        F = OpenPair(directory, name, PackageType.F, isPostEnsmallening);
        B = OpenPair(directory, name, PackageType.B, isPostEnsmallening);
    }

    public CachePairReader? Get(PackageType type) => type switch
    {
        PackageType.H => H,
        PackageType.F => F,
        PackageType.B => B,
        _ => null,
    };

    public void ReadAllTocs(bool includeDeleted = false)
    {
        H?.ReadToc(includeDeleted);
        F?.ReadToc(includeDeleted);
        B?.ReadToc(includeDeleted);
    }

    private static CachePairReader? OpenPair(string directory, string name, PackageType type, bool isPostEnsmallening)
    {
        char prefix = (char)type;
        string tocPath = Path.Combine(directory, $"{prefix}.{name}.toc");
        string cachePath = Path.Combine(directory, $"{prefix}.{name}.cache");
        if (!File.Exists(tocPath) && !File.Exists(cachePath))
        {
            return null;
        }
        return new CachePairReader(tocPath, cachePath, isPostEnsmallening);
    }

    public void Dispose()
    {
        H?.Dispose();
        F?.Dispose();
        B?.Dispose();
    }
}
