using System.Buffers.Binary;
using System.Text;

namespace Awc.Plugin.Lotus.Toc;

/// <summary>
/// Port of <c>lotus-lib/src/toc/toc.rs</c>. Reads Warframe/Soulframe 96-byte TOC entries
/// into an in-memory directory tree with case-insensitive path lookup.
/// </summary>
public sealed class LotusToc
{
    public const int HeaderSize = 8;
    public const int EntrySize = 96; // i64 offset + i64 timestamp + 4*i32 + 64-byte UTF-8 name

    private readonly string _tocPath;
    private readonly List<LotusTocNode> _directories = [];
    private readonly List<LotusTocNode> _files = [];
    private readonly Dictionary<string, LotusTocNode> _lookup = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<LotusTocNode> Directories => _directories;
    public IReadOnlyList<LotusTocNode> Files => _files;
    public bool IsLoaded => _directories.Count > 0;

    public LotusToc(string tocPath)
    {
        _tocPath = tocPath;
    }

    public void Read(bool includeDeleted = false)
    {
        if (IsLoaded) return;
        Clear();

        using var fs = new FileStream(_tocPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < HeaderSize)
        {
            throw new InvalidDataException($"TOC file is too short ({fs.Length} bytes): {_tocPath}");
        }

        int entryCount = (int)((fs.Length - HeaderSize) / EntrySize);
        fs.Seek(HeaderSize, SeekOrigin.Begin);

        var root = LotusTocNode.CreateRoot();
        _directories.Add(root);
        _lookup["/"] = root;

        var dirPaths = new List<string>(entryCount + 1) { string.Empty };
        var buffer = new byte[EntrySize * entryCount];
        fs.ReadExactly(buffer);

        for (int i = 0; i < entryCount; i++)
        {
            ReadOnlySpan<byte> entry = buffer.AsSpan(i * EntrySize, EntrySize);
            long cacheOffset = BinaryPrimitives.ReadInt64LittleEndian(entry[0..8]);
            long timestamp = BinaryPrimitives.ReadInt64LittleEndian(entry[8..16]);
            int compLen = BinaryPrimitives.ReadInt32LittleEndian(entry[16..20]);
            int len = BinaryPrimitives.ReadInt32LittleEndian(entry[20..24]);
            int parentDirIndex = BinaryPrimitives.ReadInt32LittleEndian(entry[28..32]);
            ReadOnlySpan<byte> nameBytes = entry[32..96];

            if (timestamp == 0 && !includeDeleted)
            {
                continue;
            }

            int nullIndex = nameBytes.IndexOf((byte)0);
            if (nullIndex < 0) nullIndex = nameBytes.Length;
            string rawName = Encoding.UTF8.GetString(nameBytes[..nullIndex]);

            string name = timestamp == 0 ? AppendDeletedSuffix(rawName) : rawName;
            string normalizedName = name.Replace('\\', '/');

            if (parentDirIndex < 0 || parentDirIndex >= _directories.Count)
            {
                throw new InvalidDataException($"Invalid parent directory index {parentDirIndex} for entry '{name}'.");
            }

            var parentNode = _directories[parentDirIndex];
            string parentPath = dirPaths[parentDirIndex];
            string fullPath = string.IsNullOrEmpty(parentPath)
                ? "/" + normalizedName
                : $"/{parentPath}/{normalizedName}";
            string lookupKey = fullPath.ToLowerInvariant();

            if (cacheOffset == -1)
            {
                var dirNode = LotusTocNode.CreateDirectory(name, fullPath);
                parentNode.AddChild(dirNode);
                dirPaths.Add(string.IsNullOrEmpty(parentPath) ? normalizedName : $"{parentPath}/{normalizedName}");
                _lookup[lookupKey] = dirNode;
                _directories.Add(dirNode);
            }
            else
            {
                var fileNode = LotusTocNode.CreateFile(name, fullPath, cacheOffset, timestamp, compLen, len);
                parentNode.AddChild(fileNode);
                _lookup[lookupKey] = fileNode;
                _files.Add(fileNode);
            }
        }
    }

    public void Clear()
    {
        _directories.Clear();
        _files.Clear();
        _lookup.Clear();
    }

    public LotusTocNode? GetDirectoryNode(string path) =>
        GetNode(path) is { Kind: LotusNodeKind.Directory } node ? node : null;

    public LotusTocNode? GetFileNode(string path) =>
        GetNode(path) is { Kind: LotusNodeKind.File } node ? node : null;

    private LotusTocNode? GetNode(string path)
    {
        if (!IsLoaded || string.IsNullOrEmpty(path)) return null;
        string norm = path.Replace('\\', '/').ToLowerInvariant();
        if (_lookup.TryGetValue(norm, out var node)) return node;
        if (norm.StartsWith('/'))
        {
            return _lookup.TryGetValue(norm[1..], out node) ? node : null;
        }
        return _lookup.TryGetValue("/" + norm, out node) ? node : null;
    }

    private static string AppendDeletedSuffix(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot >= 0
            ? name[..dot] + ".deleted" + name[dot..]
            : name + ".deleted";
    }
}
