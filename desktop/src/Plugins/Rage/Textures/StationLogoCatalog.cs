using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Awc.Core.Storage;

namespace Awc.Plugin.Rage.Textures;

/// <summary>
/// Port of <c>extractor/awc_icons.py</c>: exact slug naming, <c>SAME_LOGO</c> &amp; <c>(Mix)</c> resolution,
/// 32 <c>ttdb_ui.ttpf</c> asset keys, and pure-C# PNG writing (zero Pillow/external dependencies).
/// </summary>
public static partial class StationLogoCatalog
{
    public static readonly IReadOnlyDictionary<string, ulong> StationKeys = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase)
    {
        ["Afrobank FM"] = 12245507167093416674UL,
        ["Back Country Radio"] = 16795714522819186833UL,
        ["Bodega The DJ"] = 17039944992553854662UL,
        ["Circoloco Records Radio"] = 2175413633023915155UL,
        ["Cocoteo FM"] = 1173015381457134819UL,
        ["Dirty South Classics"] = 3336880137511975214UL,
        ["Emotion 98.3"] = 13942064450226070796UL,
        ["Flash FM"] = 4461841684503721532UL,
        ["Gloriana Blues Radio"] = 3193992257570992123UL,
        ["Honey FM"] = 18260953674206409424UL,
        ["Kaleidoscope FM"] = 16012335521546458767UL,
        ["Leonida Jazz Radio"] = 13404308210168051815UL,
        ["Radio La Ola"] = 1328110711360071785UL,
        ["Radio On-U"] = 14262925714437913040UL,
        ["Stockyard FM"] = 1178477634407948612UL,
        ["Symphony FM"] = 11064473243466034039UL,
        ["The Chamber 106.6"] = 11926422907678209697UL,
        ["The Sniper Of La Perle"] = 1200660029869278654UL,
        ["The Wipe Talk Radio"] = 1649912805196772093UL,
        ["V-Rock"] = 859321332381681553UL,
        ["Vice City FM"] = 13940589714920136956UL,
        ["Vice City Rap Radio"] = 15555537565538920778UL,
        ["WKTT Talk Radio"] = 2259141511428128088UL,
        ["Worldwide FM"] = 4853129926419308999UL,
        ["Thrillbilly Mud Club"] = 5000657249313955474UL,
        ["Jack of Hearts"] = 6811332632485254002UL,
        ["VYB"] = 11378843460216095013UL,
        // Podcast covers
        ["Drunk Kings"] = 17313509892237327231UL,
        ["Final Act"] = 2934041327297051089UL,
        ["Fuck Marry Murder"] = 4824653680872706417UL,
        ["The Safe Trap"] = 10616877626666773796UL,
        ["Vice City True Stories"] = 15150795830351651194UL,
    };

    private static readonly Dictionary<string, string> SameLogo = new(StringComparer.OrdinalIgnoreCase)
    {
        ["The Vault (Club)"] = "The Vault Radio",
        ["DJ Stevie J"] = "VYB",
    };

    [GeneratedRegex(@"\s*\(Mix\)$", RegexOptions.IgnoreCase)]
    private static partial Regex MixSuffixRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlnumRegex();

    public static string Slug(string station)
    {
        if (string.IsNullOrWhiteSpace(station)) return string.Empty;
        string s = MixSuffixRegex().Replace(station.Trim(), string.Empty);
        if (SameLogo.TryGetValue(s, out string? mapped))
        {
            s = mapped;
        }
        return NonAlnumRegex().Replace(s.ToLowerInvariant(), "_").Trim('_');
    }

    public static string ResolveIconPath(string station, AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        string slug = Slug(station);
        if (string.IsNullOrEmpty(slug)) return string.Empty;
        string fileName = slug + ".png";

        // 1. New .NET icons folder
        string pNext = Path.Combine(paths.IconsDir, fileName);
        if (File.Exists(pNext)) return pNext;

        // 2. Legacy Python icons folder (read-only fallback)
        string pLegacy = Path.Combine(paths.LegacyRoot, "icons", fileName);
        if (File.Exists(pLegacy)) return pLegacy;

        // 3. Repository bundled extractor/logos/ (for Clubmixes, The Vault Radio, etc.)
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string cand = Path.Combine(dir, "extractor", "logos", fileName);
            if (File.Exists(cand)) return cand;
            dir = Directory.GetParent(dir)?.FullName;
        }

        return string.Empty;
    }

    public const int IconSize = 256;
    public const string PoolFileName = "ttdb_ui.ttpf";
    private static readonly HashSet<string> RoundBadges = new(StringComparer.OrdinalIgnoreCase)
    {
        "Jack of Hearts",
        "VYB",
    };

    public static string FindPool(string rpfPath)
    {
        if (string.IsNullOrWhiteSpace(rpfPath)) return string.Empty;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(rpfPath));
        if (string.IsNullOrEmpty(dir)) return string.Empty;
        string p = Path.Combine(dir, PoolFileName);
        return File.Exists(p) ? p : string.Empty;
    }

    private static int ReadPngWidth(string path)
    {
        try
        {
            Span<byte> head = stackalloc byte[24];
            using var fs = File.OpenRead(path);
            if (fs.Read(head) < 24) return 0;
            return head[1] == (byte)'P' && head[2] == (byte)'N' && head[3] == (byte)'G'
                ? BinaryPrimitives.ReadInt32BigEndian(head[16..20])
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static List<string> MissingStations(AppPaths? paths = null)
    {
        paths ??= AppPaths.Default;
        var missing = new List<string>();
        foreach (string station in StationKeys.Keys)
        {
            string p = Path.Combine(paths.IconsDir, Slug(station) + ".png");
            if (!File.Exists(p) || ReadPngWidth(p) < IconSize)
            {
                missing.Add(station);
            }
        }
        return missing;
    }

    public static int ExtractMissingLogos(string ttpfPath, AppPaths? paths = null, Action<double>? progress = null)
    {
        paths ??= AppPaths.Default;
        if (string.IsNullOrWhiteSpace(ttpfPath) || !File.Exists(ttpfPath))
        {
            return 0;
        }

        Directory.CreateDirectory(paths.IconsDir);
        var todo = StationKeys
            .Where(kv =>
            {
                string p = Path.Combine(paths.IconsDir, Slug(kv.Key) + ".png");
                return !File.Exists(p) || ReadPngWidth(p) < IconSize;
            })
            .ToList();
        if (todo.Count == 0)
        {
            return 0;
        }

        int written = 0;
        using var pool = new TtpfTexturePool(ttpfPath);
        for (int i = 0; i < todo.Count; i++)
        {
            var (station, key) = todo[i];
            try
            {
                var logo = pool.DecodeLogo(key);
                if (logo is not null)
                {
                    int w = logo.Width;
                    int h = logo.Height;
                    byte[] pixels = logo.RgbaPixels;
                    if (RoundBadges.Contains(station))
                    {
                        pixels = SquareRoundBadge(pixels, w, h);
                    }
                    if (w != IconSize || h != IconSize)
                    {
                        pixels = ResizeBilinear(pixels, w, h, IconSize, IconSize);
                        w = IconSize;
                        h = IconSize;
                    }
                    string dst = Path.Combine(paths.IconsDir, Slug(station) + ".png");
                    WritePngRgba(dst, w, h, pixels);
                    written++;
                }
            }
            catch
            {
                // Skip individual unreadable texture
            }
            progress?.Invoke((i + 1) / (double)todo.Count);
        }

        return written;
    }

    /// <summary>
    /// Port of <c>awc_icons._squared</c>: composites a round badge onto a solid square of its edge color
    /// with a soft radial alpha transition (matching Jack of Hearts &amp; VYB).
    /// </summary>
    private static byte[] SquareRoundBadge(byte[] rgba, int w, int h)
    {
        int sx = w / 2;
        int sy = Math.Clamp(h * 9 / 100, 0, h - 1);
        int sIdx = (sy * w + sx) * 4;
        byte bgR = rgba[sIdx], bgG = rgba[sIdx + 1], bgB = rgba[sIdx + 2];

        double cx = (w - 1) * 0.5;
        double cy = (h - 1) * 0.5;
        double rx = w * 0.44;
        double ry = h * 0.44;
        double feather = 0.06;

        var dst = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            double dy = (y - cy) / ry;
            for (int x = 0; x < w; x++)
            {
                double dx = (x - cx) / rx;
                double d = Math.Sqrt(dx * dx + dy * dy);
                double alpha = d <= 1.0 - feather ? 1.0
                    : d >= 1.0 + feather ? 0.0
                    : 0.5 * (1.0 - (d - 1.0) / feather);

                int idx = (y * w + x) * 4;
                dst[idx] = (byte)Math.Clamp(Math.Round(rgba[idx] * alpha + bgR * (1.0 - alpha)), 0, 255);
                dst[idx + 1] = (byte)Math.Clamp(Math.Round(rgba[idx + 1] * alpha + bgG * (1.0 - alpha)), 0, 255);
                dst[idx + 2] = (byte)Math.Clamp(Math.Round(rgba[idx + 2] * alpha + bgB * (1.0 - alpha)), 0, 255);
                dst[idx + 3] = 255;
            }
        }
        return dst;
    }

    private static byte[] ResizeBilinear(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        double xRatio = sw / (double)dw;
        double yRatio = sh / (double)dh;
        for (int y = 0; y < dh; y++)
        {
            double sy = (y + 0.5) * yRatio - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            double fy = Math.Clamp(sy - y0, 0.0, 1.0);
            for (int x = 0; x < dw; x++)
            {
                double sx = (x + 0.5) * xRatio - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                double fx = Math.Clamp(sx - x0, 0.0, 1.0);

                int i00 = (y0 * sw + x0) * 4;
                int i10 = (y0 * sw + x1) * 4;
                int i01 = (y1 * sw + x0) * 4;
                int i11 = (y1 * sw + x1) * 4;
                int o = (y * dw + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    double top = src[i00 + c] * (1.0 - fx) + src[i10 + c] * fx;
                    double bot = src[i01 + c] * (1.0 - fx) + src[i11 + c] * fx;
                    dst[o + c] = (byte)Math.Clamp(Math.Round(top * (1.0 - fy) + bot * fy), 0, 255);
                }
            }
        }
        return dst;
    }

    /// <summary>
    /// Minimal pure-C# RGBA8888 PNG encoder (zero external image libraries required).
    /// </summary>
    public static void WritePngRgba(string path, int width, int height, byte[] rgba)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(ms, "IHDR"u8, ihdr);

        using var idatRaw = new MemoryStream();
        using (var zs = new ZLibStream(idatRaw, CompressionLevel.Fastest, leaveOpen: true))
        {
            int stride = width * 4;
            for (int y = 0; y < height; y++)
            {
                zs.WriteByte(0); // filter type None
                zs.Write(rgba, y * stride, stride);
            }
        }
        WriteChunk(ms, "IDAT"u8, idatRaw.ToArray());
        WriteChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);

        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, ms.ToArray());
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);
        s.Write(type);
        s.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, ~crc);
        s.Write(lenBuf);
    }

    private static readonly uint[] PngCrcTable = BuildCrcTable();
    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            t[n] = c;
        }
        return t;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> buf)
    {
        foreach (byte b in buf) crc = PngCrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
