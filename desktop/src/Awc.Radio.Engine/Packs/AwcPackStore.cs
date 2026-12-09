using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Awc.Radio.Engine.Packs;

public sealed record PackEntryInfo(string Name, long Offset, long Length);

/// <summary>
/// Full binary reader and writer for the <c>AWCPACK1</c> format (<c>.radiopak</c>, <c>.podpak</c>,
/// <c>.newspak</c>, <c>.playlistpak</c>, <c>.scorepak</c>), compatible with <c>radio/awc_android.py</c>
/// and the Android <c>AWC-Radio(next)</c> app.
///
/// Header layout (32 bytes, exact match to radio/awc_android.py & Android Pack.java):
/// [0..8]   Magic "AWCPACK1" (ASCII)
/// [8..12]  Version (u32 LE = 1)
/// [12..16] Reserved (u32 LE = 0)
/// [16..24] IndexOffset (u64 LE)
/// [24..32] IndexLength (u64 LE, UTF-8 JSON manifest)
/// </summary>
public sealed class AwcPackWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly Dictionary<string, (long Offset, long Length)> _entries = new(StringComparer.Ordinal);
    private bool _finalized;

    public AwcPackWriter(string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        _stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> placeholder = stackalloc byte[AwcPackFormat.HeaderSize];
        _stream.Write(placeholder);
    }

    public void AddEntry(string name, ReadOnlySpan<byte> data)
    {
        long offset = _stream.Position;
        _stream.Write(data);
        _entries[name] = (offset, data.Length);
    }

    public void AddFile(string name, string sourceFilePath)
    {
        long offset = _stream.Position;
        using var src = File.OpenRead(sourceFilePath);
        src.CopyTo(_stream);
        _entries[name] = (offset, _stream.Position - offset);
    }

    public void Finish(IReadOnlyDictionary<string, object?> manifestMetadata)
    {
        if (_finalized)
        {
            return;
        }

        var manifest = new Dictionary<string, object?>(manifestMetadata)
        {
            ["v"] = AwcPackFormat.Version,
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["files"] = _entries.ToDictionary(
                kv => kv.Key,
                kv => new long[] { kv.Value.Offset, kv.Value.Length }),
        };
        if (manifest.TryGetValue("signature", out var sigVal) && !manifest.ContainsKey("sig"))
        {
            manifest["sig"] = sigVal;
        }

        byte[] indexBytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        long indexOffset = _stream.Position;
        _stream.Write(indexBytes);

        Span<byte> header = stackalloc byte[AwcPackFormat.HeaderSize];
        Encoding.ASCII.GetBytes(AwcPackFormat.Magic, header[0..8]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], AwcPackFormat.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..16], 0u);
        BinaryPrimitives.WriteUInt64LittleEndian(header[16..24], (ulong)indexOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(header[24..32], (ulong)indexBytes.Length);
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.Write(header);
        _stream.Flush();
        _finalized = true;
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// Binary reader for <c>AWCPACK1</c> packs (<c>.radiopak</c>, <c>.podpak</c>, <c>.scorepak</c>, etc.).
/// </summary>
public sealed class AwcPackReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly Dictionary<string, PackEntryInfo> _entries = new(StringComparer.Ordinal);

    public string FilePath { get; }
    public string ManifestJson { get; }
    public string? Signature { get; }
    public IReadOnlyDictionary<string, PackEntryInfo> Entries => _entries;

    public AwcPackReader(string path)
    {
        FilePath = path;
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        Span<byte> header = stackalloc byte[AwcPackFormat.HeaderSize];
        if (ReadExact(_stream, header) < AwcPackFormat.HeaderSize)
        {
            throw new InvalidDataException("Truncated AWCPACK1 header.");
        }

        string magic = Encoding.ASCII.GetString(header[0..8]);
        if (magic != AwcPackFormat.Magic)
        {
            throw new InvalidDataException($"Invalid pack magic: '{magic}'.");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        if (version != AwcPackFormat.Version)
        {
            throw new InvalidDataException($"Unsupported AWCPACK version: {version}.");
        }

        long indexOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[16..24]);
        int indexLength = (int)BinaryPrimitives.ReadUInt64LittleEndian(header[24..32]);

        _stream.Seek(indexOffset, SeekOrigin.Begin);
        var idxBuf = new byte[indexLength];
        if (ReadExact(_stream, idxBuf) < indexLength)
        {
            throw new InvalidDataException("Truncated AWCPACK1 manifest.");
        }

        ManifestJson = Encoding.UTF8.GetString(idxBuf);
        using var doc = JsonDocument.Parse(ManifestJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("sig", out var sigEl) && sigEl.ValueKind == JsonValueKind.String)
        {
            Signature = sigEl.GetString();
        }
        else if (root.TryGetProperty("signature", out var sigAlt) && sigAlt.ValueKind == JsonValueKind.String)
        {
            Signature = sigAlt.GetString();
        }

        if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in filesEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() >= 2)
                {
                    _entries[prop.Name] = new PackEntryInfo(prop.Name, prop.Value[0].GetInt64(), prop.Value[1].GetInt64());
                }
            }
        }
        else if (root.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in entriesEl.EnumerateObject())
            {
                if (prop.Value.TryGetProperty("offset", out var offEl) && prop.Value.TryGetProperty("length", out var lenEl))
                {
                    _entries[prop.Name] = new PackEntryInfo(prop.Name, offEl.GetInt64(), lenEl.GetInt64());
                }
            }
        }
    }

    public byte[] ReadEntryBytes(string entryName)
    {
        if (!_entries.TryGetValue(entryName, out var info))
        {
            throw new KeyNotFoundException($"Pack entry '{entryName}' not found.");
        }

        var buf = new byte[info.Length];
        _stream.Seek(info.Offset, SeekOrigin.Begin);
        int got = ReadExact(_stream, buf);
        return got == buf.Length ? buf : buf[..got];
    }

    public static string? TryReadSignature(string packPath)
    {
        if (!File.Exists(packPath))
        {
            return null;
        }

        try
        {
            using var reader = new AwcPackReader(packPath);
            return reader.Signature;
        }
        catch
        {
            return null;
        }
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

    public void Dispose() => _stream.Dispose();
}
