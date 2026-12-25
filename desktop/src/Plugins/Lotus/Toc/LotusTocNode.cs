namespace Awc.Plugin.Lotus.Toc;

public enum LotusNodeKind
{
    Directory,
    File,
}

/// <summary>Directory or file node parsed from a Lotus <c>.toc</c> index.</summary>
public sealed class LotusTocNode
{
    private readonly List<LotusTocNode> _children = [];

    public string Name { get; }
    public string FullPath { get; }
    public LotusNodeKind Kind { get; }
    public LotusTocNode? Parent { get; private set; }
    public long CacheOffset { get; }
    public long Timestamp { get; }
    public int CompressedLength { get; }
    public int Length { get; }
    public bool IsEmpty => Length == 0;
    public IReadOnlyList<LotusTocNode> Children => _children;

    private LotusTocNode(
        string name,
        string fullPath,
        LotusNodeKind kind,
        long cacheOffset,
        long timestamp,
        int compressedLength,
        int length)
    {
        Name = name;
        FullPath = fullPath;
        Kind = kind;
        CacheOffset = cacheOffset;
        Timestamp = timestamp;
        CompressedLength = compressedLength;
        Length = length;
    }

    public static LotusTocNode CreateRoot() =>
        new(string.Empty, "/", LotusNodeKind.Directory, -1, 0, 0, 0);

    public static LotusTocNode CreateDirectory(string name, string fullPath) =>
        new(name, fullPath, LotusNodeKind.Directory, -1, 0, 0, 0);

    public static LotusTocNode CreateFile(
        string name,
        string fullPath,
        long cacheOffset,
        long timestamp,
        int compressedLength,
        int length) =>
        new(name, fullPath, LotusNodeKind.File, cacheOffset, timestamp, compressedLength, length);

    internal void AddChild(LotusTocNode child)
    {
        child.Parent = this;
        _children.Add(child);
    }

    public LotusTocNode? GetChild(string name) =>
        _children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
}
