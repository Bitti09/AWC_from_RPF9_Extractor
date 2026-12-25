using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Awc.Plugin.Rage.Hashing;
using Awc.Plugin.Rage.Rpf;
using Awc.Core;

namespace Awc.Plugin.Rage.Config;

/// <summary>
/// Port of <c>extractor/awc_config.py</c>: inflates zlib config blocks at the head of <c>audio.rpf</c>,
/// extracts internal ASCII strings, resolves stream IDs via JOAAT, and discovers station names.
/// </summary>
public static partial class GameConfigReader
{
    public const int ConfigScanLimitBytes = 64 << 20; // 64 MiB head region before first ADAT
    private const int MaxZlibSliceBytes = 1 << 20;    // 1 MiB max per config zlib stream

    private static readonly HashSet<string> UpperWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "fm", "dj", "tv", "ig", "ii", "iii", "usa", "uk"
    };

    [GeneratedRegex(@"[\x20-\x7e]{4,120}", RegexOptions.Compiled)]
    private static partial Regex PrintableAsciiRegex();

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.Compiled)]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"core\.radiostation\.([a-z0-9_]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StationSlugRegex();

    public static List<byte[]> InflateConfigStreams(string rpfPath)
    {
        using var fs = new FileStream(rpfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        int readLen = (int)Math.Min(ConfigScanLimitBytes, fs.Length);
        var buf = new byte[readLen];
        int got = ReadExact(fs, buf);

        int limit = FindFirstAdat(buf.AsSpan(0, got));
        if (limit < 0)
        {
            limit = got;
        }

        return InflateZlibBlocks(buf.AsSpan(0, limit));
    }

    /// <summary>
    /// Offset of the first valid AWC bank (<c>ADAT</c> with version 1, 1..65536 streams, info offset 0x10..0xFFF0).
    /// Matches <c>awc_config.first_adat</c>.
    /// </summary>
    public static int FindFirstAdat(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 16; i++)
        {
            if (data[i] == (byte)'A' && data[i + 1] == (byte)'D' && data[i + 2] == (byte)'A' && data[i + 3] == (byte)'T')
            {
                ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(i + 4, 2));
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 8, 4));
                uint info = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 12, 4));
                if (ver == 1 && count >= 1 && count <= 65536 && info >= 0x10 && info <= 0xFFF0)
                {
                    return i;
                }
            }
        }
        return -1;
    }

    public static List<byte[]> InflateZlibBlocks(ReadOnlySpan<byte> data)
    {
        var results = new List<byte[]>();
        // Copy once to a backing array so MemoryStream slices don't allocate per probe.
        byte[] backing = data.ToArray();
        int pos = 0;
        while (pos + 2 < backing.Length)
        {
            if (backing[pos] == 0x78 && backing[pos + 1] is 0x01 or 0x5E or 0x9C or 0xDA)
            {
                var inflated = ZlibHelper.TryInflateExact(backing, pos, MaxZlibSliceBytes);
                if (inflated is { Content.Length: >= 16 } res)
                {
                    results.Add(res.Content);
                    pos = Math.Max(pos + 2, res.ExactEnd);
                    continue;
                }
            }

            pos++;
        }

        return results;
    }

    public static HashSet<string> ExtractConfigStrings(IEnumerable<byte[]> blobs)
    {
        var strings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var blob in blobs)
        {
            string ascii = Encoding.Latin1.GetString(blob);
            foreach (Match m in PrintableAsciiRegex().Matches(ascii))
            {
                strings.Add(m.Value);
            }
        }
        return strings;
    }

    public static Dictionary<uint, string> ResolveStreamIds(
        IEnumerable<string> configStrings,
        IReadOnlySet<uint> wantedStreamIds)
    {
        var raw = ResolveStreamIdsRaw(configStrings, wantedStreamIds);
        var pretty = new Dictionary<uint, string>(raw.Count);
        foreach (var (k, v) in raw) pretty[k] = PrettySlug(v);
        return pretty;
    }

    public static Dictionary<uint, string> ResolveStreamIdsRaw(
        IEnumerable<string> configStrings,
        IReadOnlySet<uint> wantedStreamIds)
    {
        var wantByMasked = new Dictionary<uint, uint>(wantedStreamIds.Count);
        foreach (uint id in wantedStreamIds)
        {
            wantByMasked.TryAdd(id & RageConstants.StreamIdMask, id);
        }

        var resolved = new Dictionary<uint, string>();
        var variants = new List<string>(5);
        foreach (string s in configStrings)
        {
            variants.Clear();
            variants.Add(s);

            string norm = NormalizeName(s);
            if (!string.IsNullOrEmpty(norm) && norm != s)
            {
                variants.Add(norm);
            }

            int dotIdx = s.LastIndexOf('.');
            if (dotIdx >= 0 && dotIdx + 1 < s.Length)
            {
                variants.Add(s[(dotIdx + 1)..]);
            }

            // Config stores 1-2 length/tag bytes in front of some names (e.g. "d&SymphonyFM_Prokofiev_...")
            if (s.Length >= 14)
            {
                variants.Add(s[1..]);
                variants.Add(s[2..]);
            }

            foreach (string v in variants)
            {
                if (!IsPlausibleStreamIdentifier(v)) continue;
                uint h = Joaat.Hash(v) & RageConstants.StreamIdMask;
                if (wantByMasked.TryGetValue(h, out uint fullId) && !resolved.ContainsKey(fullId))
                {
                    resolved[fullId] = v;
                }
            }
        }
        return resolved;
    }

    /// <summary>
    /// Filters out random binary ASCII runs (e.g. "7=qu", "@ Arf") that collide on 29-bit joaat hashes:
    /// real RAGE stream/sound identifiers start with an alphanumeric char, contain only [A-Za-z0-9_.-],
    /// and include at least one letter.
    /// </summary>
    private static bool IsPlausibleStreamIdentifier(string s)
    {
        if (s.Length < 4 || !char.IsAsciiLetterOrDigit(s[0])) return false;
        bool hasLetter = false;
        foreach (char c in s)
        {
            if (char.IsAsciiLetter(c)) hasLetter = true;
            else if (!char.IsAsciiDigit(c) && c is not ('_' or '.' or '-')) return false;
        }
        return hasLetter;
    }

    public static List<string> ExtractStationSlugs(IEnumerable<string> configStrings)
    {
        var stations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string s in configStrings)
        {
            foreach (Match m in StationSlugRegex().Matches(s))
            {
                string slug = m.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(slug))
                {
                    stations.Add(PrettySlug(slug));
                }
            }
        }
        return stations.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static (Dictionary<uint, string> RawNames, List<string> Stations) ReadNames(
        string rpfPath,
        IReadOnlySet<uint> wantedStreamIds)
    {
        var blobs = InflateConfigStreams(rpfPath);
        var strings = ExtractConfigStrings(blobs);
        return (ResolveStreamIdsRaw(strings, wantedStreamIds), ExtractStationSlugs(strings));
    }

    public static string NormalizeName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        return NonAlnumRegex().Replace(s.Trim().ToLowerInvariant(), "_").Trim('_');
    }

    public static string PrettySlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return string.Empty;
        }

        var parts = slug.Split(['_', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            parts[i] = UpperWords.Contains(p)
                ? p.ToUpperInvariant()
                : char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant();
        }
        return string.Join(' ', parts);
    }

    private static int ReadExact(Stream s, Span<byte> buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf[total..]);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
