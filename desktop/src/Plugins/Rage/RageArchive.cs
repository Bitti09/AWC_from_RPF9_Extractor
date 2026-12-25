using Awc.Plugin.Rage.Containers;
using Awc.Core.Games;

namespace Awc.Plugin.Rage;

/// <summary>Neutral archive facade over one RAGE .awc file or .rpf archive.</summary>
public sealed class RageArchive : IGameDataArchive
{
    private readonly string _path;
    private readonly List<RageContainer> _containers = [];

    public string GameId => "rage";

    public RageArchive(string path)
    {
        _path = path;
        Load();
    }

    private void Load()
    {
        string ext = Path.GetExtension(_path);
        if (string.Equals(ext, ".awc", StringComparison.OrdinalIgnoreCase))
        {
            TryAdd(_path, 0, null);
            return;
        }

        var (items, _) = AwcScanner.ScanContainer(_path);
        foreach (var item in items)
        {
            TryAdd(item.Path, item.BaseOffset, item.Length);
        }
    }

    private void TryAdd(string path, long baseOffset, long? length)
    {
        try
        {
            var awc = new AwcFile(path, baseOffset, length);
            if (awc.Streams.Count > 0)
            {
                _containers.Add(new RageContainer(awc, null, "music"));
                return;
            }
        }
        catch (Exception ex) when (ex is AwcError or IOException or InvalidOperationException or ArgumentException)
        {
            // Try the general bank reader below.
        }

        try
        {
            var bank = new AwcBankFile(path, baseOffset, length);
            if (bank.Streams.Count > 0)
            {
                _containers.Add(new RageContainer(null, bank, "bank"));
            }
        }
        catch (Exception ex) when (ex is AwcError or IOException or InvalidOperationException or ArgumentException)
        {
            // Unusable container slice: skip it.
        }
    }

    public IEnumerable<IAudioEntryHandle> EnumerateAudio()
    {
        foreach (var container in _containers)
        {
            var streams = container.Awc?.Streams ?? container.Bank!.Streams;
            for (int i = 0; i < streams.Count; i++)
            {
                yield return new RageEntryHandle(container, i, streams[i], container.Kind);
            }
        }
    }

    public Stream OpenAudio(IAudioEntryHandle handle)
    {
        if (handle is not RageEntryHandle rage)
        {
            throw new ArgumentException("Handle was not produced by this RAGE archive.", nameof(handle));
        }

        return rage.OpenData();
    }

    public void Dispose()
    {
        _containers.Clear();
    }

    private sealed record RageContainer(AwcFile? Awc, AwcBankFile? Bank, string Kind);

    private sealed class RageEntryHandle(RageContainer container, int index, AwcStream entry, string kind) : IAudioEntryHandle
    {
        public IAudioEntry Entry { get; } = entry;
        public int Channel => 0;
        public string Source => container.Awc?.FilePath ?? container.Bank!.FilePath;
        public long BaseOffset => container.Awc?.BaseOffset ?? container.Bank!.BaseOffset;
        public string Kind { get; } = kind;

        public Stream OpenData()
        {
            if (container.Bank is { } bank)
            {
                var (offset, size) = bank.Data[index];
                return ReadSlice(Source, BaseOffset + offset, size);
            }

            var awc = container.Awc!;
            return ReadSlice(Source, awc.BaseOffset + awc.DataOffset, awc.DataSize);
        }

        private static Stream ReadSlice(string path, long offset, long size)
        {
            int len = checked((int)Math.Min(size, int.MaxValue));
            var buf = new byte[len];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(offset, SeekOrigin.Begin);
            int read = 0;
            while (read < len)
            {
                int n = fs.Read(buf, read, len - read);
                if (n == 0) break;
                read += n;
            }

            return new MemoryStream(buf, 0, read, writable: false);
        }
    }
}
