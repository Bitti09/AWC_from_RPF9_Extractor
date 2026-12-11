using System.Buffers.Binary;
using System.Globalization;
using Awc.Core.Json;
using System.Text;
using System.Text.Encodings.Web;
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
    private readonly string _finalPath;
    private readonly string _partPath;
    private readonly FileStream _stream;
    private readonly Dictionary<string, (long Offset, long Length)> _entries = new(StringComparer.Ordinal);
    private bool _finalized;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // json.dumps(ensure_ascii=False)
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public AwcPackWriter(string outputPath)
    {
        // Python PackWriter: write "<pack>.part" and os.replace() it on finish, so a cancelled or
        // crashed export never leaves a truncated pack that the Android app would try to read.
        _finalPath = Path.GetFullPath(outputPath);
        _partPath = _finalPath + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(_finalPath)!);
        _stream = new FileStream(_partPath, FileMode.Create, FileAccess.Write, FileShare.None);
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

        var manifest = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            // radio/awc_android.py:721: "created" is ISO-8601 UTC ("YYYY-MM-DDTHH:MM:SSZ"), not a Unix timestamp,
            // and meta key order is "v", "created", "sig", entries…, "files".
            ["v"] = AwcPackFormat.Version,
            ["created"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        foreach (var kv in manifestMetadata)
        {
            if (kv.Key is "v" or "created" or "files")
            {
                continue;
            }
            manifest[kv.Key] = kv.Value;
        }
        manifest["files"] = _entries.ToDictionary(
            kv => kv.Key,
            kv => new long[] { kv.Value.Offset, kv.Value.Length });
        if (manifest.TryGetValue("signature", out var sigVal) && !manifest.ContainsKey("sig"))
        {
            manifest["sig"] = sigVal;
        }

        // radio/awc_android.py PackWriter.finish: json.dumps(meta, ensure_ascii=False, separators=(",", ":"))
        byte[] indexBytes = Encoding.UTF8.GetBytes(PythonJson.DumpCompact(manifest));
        // NOTE: json.dumps writes lists compactly and lets floats use repr(); STJ matches both closely
        // enough for the Android org.json reader, and the signature itself is computed separately
        // over the station entries via PythonJson.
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
        _stream.Dispose();
        _disposed = true;
        File.Move(_partPath, _finalPath, overwrite: true);
        _finalized = true;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _stream.Dispose();
            _disposed = true;
        }

        if (!_finalized)
        {
            try { File.Delete(_partPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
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

    /// <summary>
    /// The <c>sig</c> fingerprint stored in a *complete* pack, or <c>null</c> (no file, damaged, or only
    /// partly written). Exact port of <c>radio/awc_android.py::read_signature</c>: the header must point
    /// at a manifest that ends at the end of the file, and every item the manifest names must have its
    /// <c>t/<k></c> track (or, with a <c>mix</c> recipe, every stem it mixes) inside the pack.
    /// </summary>
    public static string? TryReadSignature(string packPath)
    {
        if (!File.Exists(packPath))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(packPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long fileSize = fs.Length;
            Span<byte> head = stackalloc byte[AwcPackFormat.HeaderSize];
            if (ReadExact(fs, head) < AwcPackFormat.HeaderSize)
            {
                return null;
            }
            if (!head[..8].SequenceEqual(Encoding.ASCII.GetBytes(AwcPackFormat.Magic)))
            {
                return null;
            }

            long indexOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(head[16..24]);
            long indexLength = (long)BinaryPrimitives.ReadUInt64LittleEndian(head[24..32]);
            if (indexOffset < AwcPackFormat.HeaderSize || indexLength <= 0 || indexLength > 64L << 20
                || indexOffset + indexLength != fileSize)
            {
                return null;
            }

            fs.Seek(indexOffset, SeekOrigin.Begin);
            var idxBuf = new byte[indexLength];
            if (ReadExact(fs, idxBuf) < (int)indexLength)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(idxBuf));
            var meta = doc.RootElement;
            if (!meta.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files.EnumerateObject())
            {
                names.Add(f.Name);
            }

            foreach (var container in new[] { "stations", "podcasts", "scores", "news", "playlists" })
            {
                if (!meta.TryGetProperty(container, out var list) || list.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (var st in list.EnumerateArray())
                {
                    foreach (var key in new[] { "songs", "jingles", "ads", "talk", "beds", "episodes", "pieces", "voices", "items" })
                    {
                        if (!st.TryGetProperty(key, out var items) || items.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }
                        foreach (var item in items.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object)
                            {
                                return null;
                            }
                            if (item.TryGetProperty("mix", out var mix) && mix.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var clip in mix.EnumerateArray())
                                {
                                    if (clip.ValueKind != JsonValueKind.Array || clip.GetArrayLength() == 0
                                        || clip[0].ValueKind != JsonValueKind.String
                                        || !names.Contains(clip[0].GetString()!))
                                    {
                                        return null;
                                    }
                                }
                            }
                            else
                            {
                                if (!item.TryGetProperty("k", out var kEl) || kEl.ValueKind != JsonValueKind.String
                                    || !names.Contains("t/" + kEl.GetString()))
                                {
                                    return null;
                                }
                            }
                        }
                    }
                }
            }

            // Python: str(meta.get("sig", "")) — a missing fingerprint is "", never a match.
            return meta.TryGetProperty("sig", out var sig) && sig.ValueKind == JsonValueKind.String
                ? sig.GetString()
                : string.Empty;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or KeyNotFoundException or FormatException or OverflowException)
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
