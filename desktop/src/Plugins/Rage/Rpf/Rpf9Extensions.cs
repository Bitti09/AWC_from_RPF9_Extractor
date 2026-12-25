namespace Awc.Plugin.Rage.Rpf;

/// <summary>
/// File-type extension names used by RPF9 member type codes. Codes 0..18 are
/// the common table; codes 64..115 extend it with asset-specific types. The
/// platform letter prefixes resource extensions ("z" on Xbox Series, "p" on
/// PlayStation 5).
/// </summary>
public static class Rpf9Extensions
{
    private static readonly string[] Common =
    [
        ".rpf", ".zmf", ".zdr", ".zft", ".zdd", ".ztd", ".zbn", ".zbd", ".zpd", ".zbs",
        ".zsd", ".zmt", ".zsc", ".zcs", ".zdatb", ".zbdr", ".zbdd", ".zbft", ".zvert",
    ];

    private static readonly string[] Extended =
    [
        ".mrf", ".cut", ".gfx", ".zcd", ".zld", ".zpmd", ".zpm", ".zed", ".zpt", ".zmap", ".ztyp", ".zch", ".zldb",
        ".zjd", ".zad", ".znv", ".znvs", ".zpl", ".znd", ".zvr", ".zwr", ".znh", ".zfd", ".zas", ".zsm", ".zscript",
        ".zascript", ".zsma", ".iasf", ".zfc", ".zlfc", ".zcg", ".zasd", ".rdb", ".zfbs", ".zcps", ".zsp", ".ztsl", ".zmmd",
        ".zfid", ".zmsk", ".zhdat", ".znmd", ".zsmm", ".zascd", ".zrd", ".zsmam", ".zldbmt", ".znmd", ".zkit", ".zcgc", ".zcov",
    ];

    public static string? Name(byte code, char platform = 'z')
    {
        string? name = code < Common.Length
            ? Common[code]
            : code >= 64 && code - 64 < Extended.Length ? Extended[code - 64] : null;
        if (name is null || platform == 'z')
            return name;
        return name.StartsWith(".z", StringComparison.Ordinal)
            ? "." + platform + name[2..]
            : name;
    }
}
