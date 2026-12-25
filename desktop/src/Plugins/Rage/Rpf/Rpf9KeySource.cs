using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Awc.Plugin.Rage.Rpf;

/// <summary>
/// Finds the RPF9 cipher material in the user's own game executable. Only region
/// fingerprints live in the code; the tables, contexts and IVs are read at runtime.
/// </summary>
public static class Rpf9KeySource
{
    private sealed record Region(long OffsetHint, int Length, uint HeadSum, string Sha256);

    private sealed record BuildProfile(string Platform, string ExecutableName,
        Region Tables, Region Contexts, Region HeaderIv);

    public sealed record LoadedCipher(Rpf9Cipher Cipher, string ExecutablePath, string Platform, string Stamp);

    private static readonly BuildProfile[] Profiles =
    [
        new("Xbox Series", "game_scarlett_master.exe",
            new Region(0x6035D30, 0x5000, 0x00001FE0, "39dff6172873bac1b93b0aa26d2e31146404f3f40c2261492c9c45b313f1e38e"),
            new Region(0x66E6B64, 0x8800, 0x00001BDF, "1fbfd828c039ebce4ab372b3dea13943b6933cbb03cb8cf3a2ca844ac26e4968"),
            new Region(0x62FC270, 0x10, 0x000008AD, "70ad3893679946abe55fa553f19856c1f81401bee02380885084a418c64ff2e3")),
        new("PlayStation 5", "eboot.bin",
            new Region(0x9B81130, 0x5000, 0x00001FE0, "39dff6172873bac1b93b0aa26d2e31146404f3f40c2261492c9c45b313f1e38e"),
            new Region(0x9EB6C44, 0x8800, 0x00001DA7, "6736f3daa174ec1ddb5baf776de0750abc7bb253ecf502c41f508fa0cbe2ad0a"),
            new Region(0x9B0DE30, 0x10, 0x00000763, "4462efff574a1c4197a72334eb825a06c418e6874a04eabb786e2b10b9ccd5dc")),
    ];

    private const uint PayloadTableInputGap = 0xA000;
    private const uint PayloadTableMixedGap = 0xB000;
    private const int PayloadKeyBlobSize = 0x10F4;
    private const uint PayloadKeyKind = 0x2718ce5d;

    private static readonly object CacheGate = new();
    private sealed record CacheEntry(long Length, long ModifiedTicks, LoadedCipher? Loaded, string? Error);
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ExecutableNames { get; } = Profiles.Select(p => p.ExecutableName).ToArray();

    public static string? FindExecutable(string archivePath)
    {
        string? fromEnv = Environment.GetEnvironmentVariable("RPF9_EXE");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
            return Path.GetFullPath(fromEnv);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(archivePath));
        for (var info = directory is null ? null : new DirectoryInfo(directory); info != null; info = info.Parent)
        {
            foreach (BuildProfile profile in Profiles)
            {
                string candidate = Path.Combine(info.FullName, profile.ExecutableName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    public static bool TryGetCipher(string archivePath, out LoadedCipher? loaded, out string? error)
    {
        loaded = null;
        error = null;
        string? executable = FindExecutable(archivePath);
        if (executable is null)
        {
            error = $"RPF9 cipher executable not found (set RPF9_EXE or place {string.Join(" / ", ExecutableNames)} beside the archive).";
            return false;
        }
        return TryGetCipherForExecutable(executable, out loaded, out error);
    }

    public static bool TryGetCipherForExecutable(string executablePath, out LoadedCipher? loaded, out string? error)
    {
        loaded = null;
        error = null;
        try
        {
            string fullPath = Path.GetFullPath(executablePath);
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                error = "RPF9 cipher executable not found.";
                return false;
            }
            lock (CacheGate)
            {
                if (Cache.TryGetValue(fullPath, out CacheEntry? cached) &&
                    cached.Length == info.Length && cached.ModifiedTicks == info.LastWriteTimeUtc.Ticks)
                {
                    loaded = cached.Loaded;
                    error = cached.Error;
                    return loaded is not null;
                }

                try
                {
                    loaded = LoadCipher(fullPath, info);
                    Cache[fullPath] = new CacheEntry(info.Length, info.LastWriteTimeUtc.Ticks, loaded, null);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    error = ex.Message;
                    Cache[fullPath] = new CacheEntry(info.Length, info.LastWriteTimeUtc.Ticks, null, error);
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static LoadedCipher LoadCipher(string executablePath, FileInfo info)
    {
        byte[] exe = File.ReadAllBytes(executablePath);
        string name = Path.GetFileName(executablePath);
        var order = Profiles.OrderByDescending(p => string.Equals(p.ExecutableName, name, StringComparison.OrdinalIgnoreCase));
        string? firstError = null;
        foreach (BuildProfile profile in order)
        {
            try
            {
                byte[] tables = FindRegion(exe, profile.Tables, out long tablesOffset);
                byte[] contexts = FindRegion(exe, profile.Contexts, out _);
                byte[] headerIv = FindRegion(exe, profile.HeaderIv, out _);
                Rpf9Cipher.ValidateContexts(contexts);
                Rpf9PayloadCipher? payload = LoadPayloadCipher(exe, tablesOffset);
                var cipher = new Rpf9Cipher(tables, contexts, headerIv, payload);
                string stamp = $"{profile.Platform}:{info.Length:x}:{info.LastWriteTimeUtc.Ticks:x}:{profile.Tables.Sha256}";
                return new LoadedCipher(cipher, executablePath, profile.Platform, stamp);
            }
            catch (InvalidDataException ex)
            {
                firstError ??= ex.Message;
            }
        }
        throw new InvalidDataException(firstError ?? "RPF9 cipher data was not found in the executable.");
    }

    private static byte[] FindRegion(byte[] exe, Region region, out long offset)
    {
        if (region.OffsetHint >= 0 && region.OffsetHint + region.Length <= exe.Length)
        {
            ReadOnlySpan<byte> atHint = exe.AsSpan((int)region.OffsetHint, region.Length);
            if (Matches(atHint, region.Sha256))
            {
                offset = region.OffsetHint;
                return atHint.ToArray();
            }
        }

        if (exe.Length >= region.Length)
        {
            int sampleLength = Math.Min(64, region.Length);
            uint sum = 0;
            for (int i = 0; i < sampleLength; i++)
                sum += exe[i];
            long limit = exe.Length - region.Length;
            for (long candidate = 0; candidate <= limit; candidate++)
            {
                if (sum == region.HeadSum && Matches(exe.AsSpan((int)candidate, region.Length), region.Sha256))
                {
                    offset = candidate;
                    return exe.AsSpan((int)candidate, region.Length).ToArray();
                }
                sum -= exe[candidate];
                long next = candidate + sampleLength;
                if (next < exe.Length)
                    sum += exe[next];
            }
        }

        offset = -1;
        throw new InvalidDataException("This game executable build is not supported (RPF9 cipher regions not found).");
    }

    private static bool Matches(ReadOnlySpan<byte> data, string expectedHex) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(data)), expectedHex, StringComparison.OrdinalIgnoreCase);

    private static Rpf9PayloadCipher? LoadPayloadCipher(byte[] exe, long tablesOffset)
    {
        try
        {
            long inputOffset = tablesOffset + PayloadTableInputGap;
            long mixedOffset = tablesOffset + PayloadTableMixedGap;
            if (inputOffset < 0 || inputOffset + 0x1000 > exe.Length ||
                mixedOffset < 0 || mixedOffset + 0x4000 > exe.Length)
            {
                return null;
            }

            byte[] input = exe.AsSpan((int)inputOffset, 0x1000).ToArray();
            var seen = new bool[256];
            for (int i = 0; i < 256; i++)
                seen[input[i]] = true;
            for (int v = 0; v < 256; v++)
                if (!seen[v])
                    return null;

            var mixed = new uint[0x1000];
            for (int i = 0; i < mixed.Length; i++)
                mixed[i] = BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan((int)mixedOffset + i * 4, 4));

            if (!TryMapPePointer(exe, out Func<ulong, long>? resolvePointer))
                return null;

            var records = FindKeyDescriptorRecords(exe);
            if (records.Count == 0)
                return null;

            var keys = new Dictionary<uint, Rpf9PayloadCipher.Key>();
            foreach (long record in records)
            {
                if (record + 24 > exe.Length)
                    continue;
                uint id = BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan((int)record + 4, 4));
                ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(exe.AsSpan((int)record + 8, 8));
                long blobOffset = resolvePointer(pointer);
                if (blobOffset < 0 || blobOffset + PayloadKeyBlobSize > exe.Length)
                    continue;
                ReadOnlySpan<byte> blob = exe.AsSpan((int)blobOffset, PayloadKeyBlobSize);
                var words = new uint[60];
                for (int i = 0; i < words.Length; i++)
                    words[i] = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(4 + i * 4, 4));
                keys[id] = new Rpf9PayloadCipher.Key
                {
                    Kind = BinaryPrimitives.ReadUInt32LittleEndian(blob[..4]),
                    Words = words,
                    Output = blob.Slice(244, 0x1000).ToArray(),
                };
            }

            if (!keys.Values.Any(k => k.Kind == PayloadKeyKind))
                return null;
            return new Rpf9PayloadCipher(input, mixed, keys);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static bool TryMapPePointer(byte[] exe, out Func<ulong, long> resolve)
    {
        resolve = _ => -1;
        if (exe.Length < 0x40)
            return false;
        int pe = BinaryPrimitives.ReadInt32LittleEndian(exe.AsSpan(0x3C, 4));
        if (pe <= 0 || pe + 24 > exe.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan(pe, 4)) != 0x00004550)
        {
            return false;
        }

        int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(exe.AsSpan(pe + 6, 2));
        int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(exe.AsSpan(pe + 20, 2));
        int optional = pe + 24;
        if (optional + 24 > exe.Length ||
            BinaryPrimitives.ReadUInt16LittleEndian(exe.AsSpan(optional, 2)) != 0x20B)
        {
            return false;
        }
        ulong imageBase = BinaryPrimitives.ReadUInt64LittleEndian(exe.AsSpan(optional + 24, 8));
        int sectionTable = optional + optionalSize;
        if (sectionTable < 0 || sectionTable + sectionCount * 40 > exe.Length)
            return false;

        var sections = new (long Virtual, long End, long Raw)[sectionCount];
        for (int i = 0; i < sectionCount; i++)
        {
            int at = sectionTable + i * 40;
            long virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan(at + 8, 4));
            long virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan(at + 12, 4));
            long rawSize = BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan(at + 16, 4));
            long rawPointer = BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan(at + 20, 4));
            sections[i] = (virtualAddress, virtualAddress + Math.Max(virtualSize, rawSize), rawPointer);
        }

        resolve = pointer =>
        {
            if (pointer < imageBase)
                return -1;
            long rva = (long)(pointer - imageBase);
            foreach (var section in sections)
            {
                if (rva >= section.Virtual && rva < section.End)
                    return rva - section.Virtual + section.Raw;
            }
            return -1;
        };
        return true;
    }

    private static List<long> FindKeyDescriptorRecords(byte[] exe)
    {
        ReadOnlySpan<byte> blobSizeBytes = [0xF4, 0x10, 0, 0, 0, 0, 0, 0];
        int from = 0;
        while (from < exe.Length - 23)
        {
            int found = exe.AsSpan(from).IndexOf(blobSizeBytes);
            if (found < 0)
                break;
            long record = (long)from + found - 16;
            if (IsKeyRecord(exe, record))
            {
                var run = new List<long>();
                int misses = 0;
                for (long at = record; at + 24 <= exe.Length && misses < 3; at += 24)
                {
                    if (IsKeyRecord(exe, at))
                    {
                        run.Add(at);
                        misses = 0;
                    }
                    else
                    {
                        misses++;
                    }
                }
                if (run.Count >= 8)
                    return run;
            }
            from += found + 8;
        }
        return [];
    }

    private static bool IsKeyRecord(byte[] exe, long at)
    {
        if (at < 0 || at + 24 > exe.Length)
            return false;
        return BinaryPrimitives.ReadUInt32LittleEndian(exe.AsSpan((int)at, 4)) == 0x02000000 &&
               BinaryPrimitives.ReadUInt64LittleEndian(exe.AsSpan((int)at + 16, 8)) == PayloadKeyBlobSize;
    }
}
