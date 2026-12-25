using System.Buffers.Binary;
using System.Text;
using Awc.Plugin.Rage.Config;
using Awc.Plugin.Rage.Hashing;
using Awc.Plugin.Rage.Rpf;

namespace Awc.Plugin.Rage.GameData;

/// <summary>
/// 1:1 port of <c>extractor/awc_gamedata.py</c> binary <c>MetaFile</c> reader and <c>config_files(path)</c>
/// block assembler (64 KiB zlib + uncompressed aligned blocks at the head of <c>audio.rpf</c>).
/// </summary>
public sealed class MetaFile
{
    public const uint Magic = 0x045A88EA;
    public const int BlockSize = 0x10000;
    public const uint NoneRef = 0xFFFFFFFF;

    public const byte TypeListOfLists = 2;
    public const byte TypeArtist = 7;
    public const byte TypeTitle = 12;
    public const byte TypeTrack = 15;
    public const byte TypeStation = 16;
    public const byte TypeTrackList = 17;
    public const byte SoundWrapper = 8;
    public const byte SoundSimple = 12;

    private readonly byte[] _data;
    private readonly Dictionary<uint, (int Start, int End)> _index;
    private readonly uint[] _refs;

    public IReadOnlyDictionary<uint, (int Start, int End)> Index => _index;
    public IReadOnlyList<uint> Refs => _refs;

    public MetaFile(byte[] data)
    {
        if (data.Length < 12 || ReadU32(data, 8) != Magic)
        {
            throw new InvalidDataException("Not a RAGE audio MetaFile.");
        }

        _data = data;
        long length64 = ReadU32(data, 4);
        if (length64 < 0 || 8 + length64 > data.Length) throw new InvalidDataException("MetaFile length outside file.");
        int length = (int)length64;
        long p64 = 8L + length;
        for (int i = 0; i < 2; i++)
        {
            if (p64 + 4 > data.Length) throw new InvalidDataException("MetaFile header truncated.");
            p64 += 4 + ReadU32(data, (int)p64);
        }

        if (p64 + 4 > data.Length) throw new InvalidDataException("MetaFile index count out of bounds.");
        int p = (int)p64;
        long count64 = ReadU32(data, p);
        p += 4;
        if (count64 < 0 || count64 > (data.Length - p) / 8) throw new InvalidDataException("MetaFile index outside file.");
        int count = (int)count64;

        var entries = new (uint Hash, int Offset)[count];
        var uniqueOffsets = new SortedSet<int> { length };
        for (int k = 0; k < count; k++)
        {
            uint h = ReadU32(data, p + 8 * k);
            uint rawOffset = ReadU32(data, p + 8 * k + 4);
            if (rawOffset > (uint)data.Length) throw new InvalidDataException("MetaFile object offset outside file.");
            int o = (int)rawOffset;
            entries[k] = (h, o);
            uniqueOffsets.Add(o);
        }

        var sortedOffsets = uniqueOffsets.ToArray();
        var endByStart = new Dictionary<int, int>(sortedOffsets.Length);
        for (int i = 0; i + 1 < sortedOffsets.Length; i++)
        {
            endByStart[sortedOffsets[i]] = sortedOffsets[i + 1];
        }

        _index = new Dictionary<uint, (int Start, int End)>(count);
        foreach (var (h, o) in entries)
        {
            int end = endByStart.TryGetValue(o, out int e) ? e : o;
            _index[h] = (8 + o, Math.Min(data.Length, 8 + end));
        }

        int q = p + 8 * count;
        for (int i = 0; i < 3; i++)
        {
            if (q + 4 > data.Length) throw new InvalidDataException("MetaFile array truncated.");
            long cnt = ReadU32(data, q);
            if (cnt > (data.Length - q - 4) / 4) throw new InvalidDataException("MetaFile array outside file.");
            q += 4 + 4 * (int)cnt;
        }

        if (q + 4 > data.Length) throw new InvalidDataException("MetaFile ref count out of bounds.");
        long n64 = ReadU32(data, q);
        q += 4;
        if (n64 > (data.Length - q) / 8) throw new InvalidDataException("MetaFile reference table outside file.");
        int n = (int)n64;

        _refs = new uint[n];
        for (int k = 0; k < n; k++)
        {
            _refs[k] = ReadU32(data, q + 8 * k);
        }
    }

    public ReadOnlySpan<byte> Get(uint nameHash)
    {
        if (_index.TryGetValue(nameHash, out var span) && span.End > span.Start)
        {
            return _data.AsSpan(span.Start, span.End - span.Start);
        }
        return ReadOnlySpan<byte>.Empty;
    }

    public uint? HashAt(uint refIndex) => refIndex < (uint)_refs.Length ? _refs[refIndex] : null;

    public ReadOnlySpan<byte> Follow(uint refIndex)
    {
        uint? h = HashAt(refIndex);
        return h.HasValue ? Get(h.Value) : ReadOnlySpan<byte>.Empty;
    }

    public byte[]? GetBytes(uint nameHash)
    {
        var s = Get(nameHash);
        return s.IsEmpty ? null : s.ToArray();
    }

    public byte[]? FollowBytes(uint refIndex)
    {
        var s = Follow(refIndex);
        return s.IsEmpty ? null : s.ToArray();
    }

    public (uint BankHash, uint StreamHash)? ResolveWave(uint nameHash)
    {
        var d = Get(nameHash);
        if (d.Length < 5 || d[0] != SoundWrapper || d[^5] != 1) return null;
        uint refIdx = ReadU32(d, d.Length - 4);
        d = Follow(refIdx);
        if (d.IsEmpty || d[0] != SoundSimple) return null;

        for (int count = 8; count >= 0; count--)
        {
            int p = d.Length - 1 - 4 * count;
            if (p < 10 || d[p] != count) continue;
            bool ok = true;
            for (int i = 0; i < count; i++)
            {
                if (ReadU32(d, p + 1 + 4 * i) >= (uint)_refs.Length)
                {
                    ok = false;
                    break;
                }
            }
            if (ok)
            {
                return (ReadU32(d, p - 10), ReadU32(d, p - 6));
            }
        }
        return null;
    }

    public (string Title, List<string> Artists) ResolveTitle(uint refIndex)
    {
        if (refIndex == NoneRef) return (string.Empty, []);
        var d = Follow(refIndex);
        if (d.Length < 13 || d[0] != TypeTitle) return (string.Empty, []);

        var artists = new List<string>();
        if (d.Length >= 100)
        {
            int artistCount = (int)Math.Min(ReadU32(d, 96), 16u);
            for (int k = 0; k < artistCount; k++)
            {
                if (104 + 8 * k > d.Length) break;
                var a = Follow(ReadU32(d, 100 + 8 * k));
                if (a.Length > 5 && a[0] == TypeArtist)
                {
                    artists.Add(ReadCStr(a[5..]));
                }
            }
        }

        int titleEnd = Math.Min(96, d.Length);
        return (ReadCStr(d[12..titleEnd]), artists);
    }

    /// <summary>
    /// Exact 1:1 port of <c>awc_gamedata.py::config_files(path)</c>: inflates and coalesces the
    /// 64 KiB zlib + uncompressed aligned blocks at the start of <c>audio.rpf</c> before the first AWC.
    /// </summary>
    /// <summary>
    /// Reads only the object index table of a raw MetaFile (ignoring trailing reference arrays).
    /// Needed for chunk-256 curve files whose trailer layout differs from <c>music_common.dat86.rel</c>.
    /// </summary>
    public static Dictionary<uint, byte[]>? TryReadIndexOnly(byte[] data)
    {
        if (data.Length < 12 || ReadU32(data, 8) != Magic)
            return null;

        long length64 = ReadU32(data, 4);
        if (length64 <= 0 || 8 + length64 > data.Length)
            return null;
        int length = (int)length64;

        long p64 = 8L + length;
        for (int i = 0; i < 2; i++)
        {
            if (p64 + 4 > data.Length)
                return null;
            p64 += 4 + ReadU32(data, (int)p64);
        }

        if (p64 + 4 > data.Length)
            return null;
        int p = (int)p64;
        long count = ReadU32(data, p);
        p += 4;
        if (count <= 0 || count > (data.Length - p) / 8)
            return null;

        var entries = new (uint Hash, int Offset)[count];
        var offsets = new SortedSet<int> { length };
        for (int k = 0; k < count; k++)
        {
            uint h = ReadU32(data, p + 8 * k);
            int o = (int)ReadU32(data, p + 8 * k + 4);
            entries[k] = (h, o);
            if (o >= 0 && o <= length)
                offsets.Add(o);
        }

        var sorted = offsets.ToArray();
        var endBy = new Dictionary<int, int>(sorted.Length);
        for (int i = 0; i + 1 < sorted.Length; i++)
            endBy[sorted[i]] = sorted[i + 1];

        var result = new Dictionary<uint, byte[]>((int)count);
        foreach (var (h, o) in entries)
        {
            if (o < 0 || 8 + o >= data.Length)
                continue;
            int end = endBy.TryGetValue(o, out int e) ? e : o;
            int len = Math.Min(Math.Max(0, end - o), data.Length - 8 - o);
            if (len > 0)
                result[h] = data.AsSpan(8 + o, len).ToArray();
        }

        return result;
    }

    public static List<byte[]> ReadConfigFiles(string rpfPath)
    {
        using var fs = new FileStream(rpfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        int readLen = (int)Math.Min(GameConfigReader.ConfigScanLimitBytes, fs.Length);
        var buf = new byte[readLen];
        int got = 0;
        while (got < buf.Length)
        {
            int n = fs.Read(buf, got, buf.Length - got);
            if (n == 0) break;
            got += n;
        }

        int limit = GameConfigReader.FindFirstAdat(buf.AsSpan(0, got));
        if (limit < 0) limit = got;

        var files = new List<byte[]>();
        var parts = new List<byte[]>();
        int prevEnd = 0;
        int prevLen = 0;

        int pos = 0;
        while (pos + 6 < limit)
        {
            if (buf[pos] == 0x78 && buf[pos + 1] is 0x01 or 0x5E or 0x9C or 0xDA)
            {
                var inflated = ZlibHelper.TryInflateExact(buf, pos, maxSlice: 1 << 20);
                if (inflated is { Content.Length: >= 16 } res)
                {
                    int start = pos;
                    int end = res.ExactEnd;
                    if (parts.Count > 0)
                    {
                        int raw = (prevEnd + 15) & ~15;
                        if (prevLen != BlockSize)
                        {
                            files.Add(ConcatParts(parts));
                            parts.Clear();
                        }
                        else if (start - prevEnd > 16)
                        {
                            if (start > raw && (start - raw) % BlockSize == 0)
                            {
                                parts.Add(buf.AsSpan(raw, start - raw).ToArray());
                            }
                            else
                            {
                                files.Add(ConcatParts(parts));
                                parts.Clear();
                            }
                        }
                    }

                    parts.Add(res.Content);
                    prevEnd = end;
                    prevLen = res.Content.Length;
                    pos = Math.Max(pos + 2, end);
                    continue;
                }
            }
            pos++;
        }

        if (parts.Count > 0)
        {
            files.Add(ConcatParts(parts));
        }

        return files;
    }

    public static List<MetaFile> ReadMetaFiles(string rpfPath)
    {
        var metas = new List<MetaFile>();
        foreach (var raw in ReadConfigFiles(rpfPath))
        {
            try
            {
                metas.Add(new MetaFile(raw));
            }
            catch
            {
                // Not a MetaFile block
            }
        }
        return metas;
    }

    private static byte[] ConcatParts(List<byte[]> parts)
    {
        int total = parts.Sum(p => p.Length);
        var res = new byte[total];
        int off = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, res, off, p.Length);
            off += p.Length;
        }
        return res;
    }

    private static uint ReadU32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(o, 4));

    private static string ReadCStr(ReadOnlySpan<byte> s)
    {
        int nul = s.IndexOf((byte)0);
        var slice = nul >= 0 ? s[..nul] : s;
        return Encoding.Latin1.GetString(slice);
    }
}
