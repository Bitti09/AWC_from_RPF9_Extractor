using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Awc.Plugin.Rage.Containers;
using Awc.Plugin.Rage.Hashing;

namespace Awc.Plugin.Rage.Metadata;

/// <summary>
/// Reads radio &amp; podcast titles/artists from data.rpf (unencrypted PRD0 zlib text table resources).
/// </summary>
public static partial class TextTableReader
{
    private const uint Prd0Magic = 0x50524430;
    private const ulong BasePtr = 0x50000000;
    private const long MaxFileSize = 2L << 30;
    private const int MaxTid = 60_000;

    private static readonly HashSet<string> KeepCapitals = new(StringComparer.Ordinal)
    {
        "DJ", "MC", "TF", "II", "III", "IV", "FM", "UK", "USA", "TV", "NYC", "LA", "R&B",
    };

    [GeneratedRegex(@"[^\W\d_]+(?:['’][^\W\d_]+)?")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\b([DOL]['’])([a-z])(?=[a-z])")]
    private static partial Regex PrefixApostropheRegex();

    [GeneratedRegex(@"\s+(?:ft\.?|feat\.?|featuring|x|vs\.?)\s+|\s*[,&/]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistsSplitRegex();

    [GeneratedRegex(@"\(.*?\)|\[.*?\]")]
    private static partial Regex ParensRegex();

    public static string FindDataFile(string audioRpfPath)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(audioRpfPath)) ?? string.Empty;
        string candidate = Path.Combine(dir, "data.rpf");
        return File.Exists(candidate) ? candidate : string.Empty;
    }

    public static Dictionary<uint, string> ParseTable(ReadOnlySpan<byte> res)
    {
        var result = new Dictionary<uint, string>();
        if (res.Length < 64) return result;

        ulong rootRaw = BinaryPrimitives.ReadUInt64LittleEndian(res[8..16]);
        if (rootRaw < BasePtr) return result;
        long root = (long)(rootRaw - BasePtr);
        if (root < 0 || root >= res.Length) return result;

        (int Offset, int Size)? slots = null;
        (int Offset, int Size)? text = null;

        int lo = (int)(Math.Max(0, root - 0x100) & ~7L);
        int hi = (int)Math.Min(root + 0x80, res.Length - 15);
        for (int o = lo; o < hi; o += 8)
        {
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(res[o..(o + 4)]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(res[(o + 4)..(o + 8)]);
            uint ptr = BinaryPrimitives.ReadUInt32LittleEndian(res[(o + 8)..(o + 12)]);
            uint zero = BinaryPrimitives.ReadUInt32LittleEndian(res[(o + 12)..(o + 16)]);
            if (zero != 0 || ptr < BasePtr || ptr >= BasePtr + (ulong)res.Length || size < 16 || size > (uint)res.Length)
            {
                continue;
            }

            if (flags == 0x101 && slots is null) slots = ((int)(ptr - BasePtr), (int)size);
            else if (flags == 0x10 && text is null) text = ((int)(ptr - BasePtr), (int)size);
        }

        if (!slots.HasValue || !text.HasValue) return result;

        var strings = SplitNullTerminated(res.Slice(text.Value.Offset, Math.Min(text.Value.Size, res.Length - text.Value.Offset)));
        int slotEnd = Math.Min(slots.Value.Offset + slots.Value.Size, res.Length) - 15;
        for (int o = slots.Value.Offset; o < slotEnd; o += 16)
        {
            if (res[o + 4] != 0 || res[o + 5] != 0 || res[o + 6] != 0 || res[o + 7] != 0
                || res[o + 8] != 1 || res[o + 9] != 0 || res[o + 10] != 0 || res[o + 15] != 0)
            {
                continue;
            }

            uint number = BinaryPrimitives.ReadUInt32LittleEndian(res[(o + 11)..(o + 15)]);
            if (number < (uint)strings.Count)
            {
                uint key = BinaryPrimitives.ReadUInt32LittleEndian(res[o..(o + 4)]);
                result[key] = strings[(int)number];
            }
        }

        return result;
    }

    public static Dictionary<int, (string Title, string Artist)> ReadTitles(
        string audioRpfPath,
        IEnumerable<int> wantedTids,
        Dictionary<int, string>? shows = null)
    {
        string dataPath = FindDataFile(audioRpfPath);
        if (string.IsNullOrEmpty(dataPath)) return [];

        var fi = new FileInfo(dataPath);
        if (fi.Length > MaxFileSize) return [];

        try
        {
            byte[] data = File.ReadAllBytes(dataPath);
            return ReadTrackTitles(data, wantedTids, shows);
        }
        catch
        {
            return [];
        }
    }

    public static Dictionary<int, (string Title, string Artist)> ReadTrackTitles(
        byte[] data,
        IEnumerable<int> wantedTids,
        Dictionary<int, string>? shows = null)
    {
        var keys = new Dictionary<uint, (int Tid, int Slot)>();
        foreach (int tid in wantedTids)
        {
            if (tid is > 0 and < MaxTid)
            {
                keys[Joaat.Hash($"{tid}s")] = (tid, 0);
                keys[Joaat.Hash($"{tid}a")] = (tid, 1);
            }
        }

        var best = new Dictionary<int, (string Title, string Artist)>();
        int bestCount = 0;

        foreach (byte[] res in EnumerateResources(data))
        {
            var found = new Dictionary<int, string[]>();
            foreach (var (key, str) in ParseTable(res))
            {
                if (keys.TryGetValue(key, out var hit))
                {
                    if (!found.TryGetValue(hit.Tid, out var pair))
                    {
                        pair = [string.Empty, string.Empty];
                        found[hit.Tid] = pair;
                    }
                    pair[hit.Slot] = str.Trim();
                }
            }

            int titled = found.Values.Count(v => !string.IsNullOrEmpty(v[0]));
            if (titled > bestCount)
            {
                bestCount = titled;
                best = found
                    .Where(kv => !string.IsNullOrEmpty(kv.Value[0]))
                    .ToDictionary(kv => kv.Key, kv => (kv.Value[0], kv.Value[1]));

                if (shows is not null)
                {
                    shows.Clear();
                    foreach (var (tid, pair) in found)
                    {
                        if (!string.IsNullOrEmpty(pair[1]) && string.IsNullOrEmpty(pair[0]))
                        {
                            shows[tid] = pair[1];
                        }
                    }
                }
            }
        }

        return best;
    }

    public static HashSet<int> CollectTrackNumbers(IEnumerable<AwcItem> items)
    {
        var result = new HashSet<int>();
        foreach (var it in items)
        {
            if (it.TrackId.HasValue) result.Add(it.TrackId.Value);
            if (it.Cues is not null)
            {
                foreach (var cue in it.Cues)
                {
                    if (cue.Length >= 2 && cue[1].TryGetInt32(out int v))
                    {
                        result.Add(v);
                    }
                }
            }
        }
        return result;
    }

    public static List<int?> FillGaps(IReadOnlyList<int?> run)
    {
        var bases = new List<int>();
        for (int i = 0; i < run.Count; i++)
        {
            if (run[i].HasValue) bases.Add(run[i]!.Value - i);
        }

        if (bases.Count < 2 || bases.Distinct().Count() != 1)
        {
            return [.. run];
        }

        int b0 = bases[0];
        return Enumerable.Range(0, run.Count).Select(i => (int?)(b0 + i)).ToList();
    }

    public static string Pretty(string text)
    {
        if (text != text.ToUpperInvariant() || (text.Length <= 4 && !text.Contains(' ')))
        {
            return text;
        }

        string formatted = WordRegex().Replace(text, m =>
        {
            string w = m.Value;
            if (KeepCapitals.Contains(w)) return w;
            string low = w.ToLowerInvariant();
            return low is "ft" or "feat" or "vs" ? low : char.ToUpperInvariant(low[0]) + low[1..];
        });

        return PrefixApostropheRegex().Replace(formatted, m => m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant());
    }

    public static List<string> SplitArtists(string text) =>
        ArtistsSplitRegex().Split(text).Where(x => !string.IsNullOrEmpty(x)).ToList();

    public static (string Title, string Artist) Spell(string title, string artist, IReadOnlyList<CreditsSong>? songs = null, string station = "")
    {
        if (songs is { Count: > 0 })
        {
            var hit = CreditsMatcher.Lookup(songs, station, title, SplitArtists(artist));
            if (hit.HasValue) return hit.Value;
        }
        return (Pretty(title), Pretty(artist));
    }

    public static bool Agrees(string title, string artist, (string Title, string Artist) game)
    {
        if (string.IsNullOrEmpty(title) || title == "Unknown track" || string.IsNullOrEmpty(artist))
        {
            return false;
        }

        string a = CreditsMatcher.Compact(ParensRegex().Replace(title, " "));
        string b = CreditsMatcher.Compact(ParensRegex().Replace(game.Title, " "));
        bool same = a == b
            || (Math.Min(a.Length, b.Length) >= 5 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)))
            || CreditsMatcher.SequenceSimilarity(a, b) >= 0.8;

        string mine = CreditsMatcher.Compact(artist);
        var theirs = SplitArtists(game.Artist).Select(CreditsMatcher.Compact).ToList();
        return same && (!theirs.Any(x => x.Length > 0) || theirs.Any(x => x.Length > 0 && (x.Contains(mine, StringComparison.Ordinal) || mine.Contains(x, StringComparison.Ordinal))));
    }

    private static IEnumerable<byte[]> EnumerateResources(byte[] data)
    {
        var pages = new List<byte[]>();
        int end = 0;
        int pos = 0;

        while (pos < data.Length - 2)
        {
            if (data[pos] != 0x78 || data[pos + 1] is not (0x01 or 0x5E or 0x9C or 0xDA))
            {
                pos++;
                continue;
            }

            int start = pos;
            pos = start + 1;
            var got = TryInflate(data, start);
            if (!got.HasValue || got.Value.Content.Length < 64)
            {
                continue;
            }

            var (content, stop) = got.Value;
            pos = Math.Max(pos, stop);

            if (IsPrd0Head(content))
            {
                if (pages.Count > 0) yield return Concat(pages);
                pages.Clear();
                pages.Add(content);
                end = stop;
            }
            else if (pages.Count > 0 && start - end is >= 0 and <= 16)
            {
                pages.Add(content);
                end = stop;
            }
        }

        if (pages.Count > 0)
        {
            yield return Concat(pages);
        }
    }

    private static bool IsPrd0Head(byte[] c) =>
        c.Length >= 32
        && BinaryPrimitives.ReadUInt64LittleEndian(c.AsSpan(0, 8)) == 0
        && BinaryPrimitives.ReadUInt32LittleEndian(c.AsSpan(16, 4)) == Prd0Magic;

    private static (byte[] Content, int End)? TryInflate(byte[] data, int start) =>
        Awc.Plugin.Rage.Rpf.ZlibHelper.TryInflateExact(data, start, maxSlice: 1 << 20);

    private static List<string> SplitNullTerminated(ReadOnlySpan<byte> bytes)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0)
            {
                list.Add(Encoding.UTF8.GetString(bytes[start..i]));
                start = i + 1;
            }
        }
        list.Add(Encoding.UTF8.GetString(bytes[start..]));
        return list;
    }

    private static byte[] Concat(List<byte[]> chunks)
    {
        int len = chunks.Sum(c => c.Length);
        var buf = new byte[len];
        int offset = 0;
        foreach (var c in chunks)
        {
            Buffer.BlockCopy(c, 0, buf, offset, c.Length);
            offset += c.Length;
        }
        return buf;
    }
}
