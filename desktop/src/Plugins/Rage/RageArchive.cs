using Awc.Audio;
using Awc.Core.Games;
using Awc.Plugin.Rage.Audio;
using Awc.Plugin.Rage.Containers;

namespace Awc.Plugin.Rage;

/// <summary>Neutral archive facade over one RAGE .awc file or .rpf archive.</summary>
public sealed class RageArchive : IGameDataArchive
{
    private readonly string _path;
    private readonly bool _useScanCache;
    private readonly List<RageContainer> _containers = [];

    public string GameId => RagePlugin.Id;

    public RageArchive(string path, bool useScanCache = true)
    {
        _path = path;
        _useScanCache = useScanCache;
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

        var scan = AwcScanner.ScanContainerCached(_path, null, default, useCache: _useScanCache);
        foreach (var item in scan.Items)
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

    public IEnumerable<IAudioEntryHandle> EnumerateAudio(
        Action<double, string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int total = _containers.Count;
        for (int c = 0; c < total; c++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var container = _containers[c];
            progress?.Invoke(total > 0 ? (c + 1) / (double)total : 1.0, Path.GetFileName(container.Awc?.FilePath ?? container.Bank!.FilePath));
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

    internal IAwcOpusPacketSource? OpenOpusPackets(IAudioEntryHandle handle, bool applyHeadroom = true)
    {
        if (handle is not RageEntryHandle rage || rage.Entry.Codec != AudioCodec.Opus)
        {
            return null;
        }

        return rage.OpenOpusPackets(applyHeadroom);
    }

    internal (AwcFile? Awc, AwcBankFile? Bank, int Index)? TryGetContainer(IAudioEntryHandle handle) =>
        handle is RageEntryHandle rage ? rage.GetContainerRef() : null;

    public IReadOnlyList<AudioMarker> GetMarkers(IAudioEntryHandle handle)
    {
        if (handle is not RageEntryHandle rage || rage.GetContainerRef().Awc is not { } awc)
        {
            return [];
        }

        return awc.Markers.Cast<AudioMarker>().ToList();
    }

    public IReadOnlyList<AudioInfoRow> GetInfoRows(IAudioEntryHandle handle)
    {
        if (handle.Entry is not AwcStream stream)
        {
            return [];
        }

        var rows = new List<AudioInfoRow>
        {
            new("RAGE", "Stream ID", $"{stream.Id:X8}"),
            new("RAGE", "Headroom", $"{-stream.Headroom / 100.0:0.00} dB"),
            new("RAGE", "Peak", stream.Peak is { } pk ? $"0x{pk:X8}" : "—"),
            new("RAGE", "Loop", stream.Loop.LoopEnd > stream.Loop.LoopBegin ? $"{stream.Loop.LoopBegin}..{stream.Loop.LoopEnd}" : "—"),
            new("RAGE", "Play range", stream.Loop.PlayEnd > 0 ? $"{stream.Loop.PlayBegin}..{stream.Loop.PlayEnd}" : "—"),
        };

        if (stream.RawChunks.Count > 0)
        {
            rows.Add(new("RAGE", "Raw chunks", string.Join(", ", stream.RawChunks.Select(c => $"0x{c.Type:X2} ({c.Data.Length} B)"))));
        }

        return rows;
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
        public long PayloadSize => container.Bank is { } bank ? bank.Data[index].Size : container.Awc!.DataSize;

        public (AwcFile? Awc, AwcBankFile? Bank, int Index) GetContainerRef() => (container.Awc, container.Bank, index);

        public Stream OpenData()
        {
            if (container.Bank is { } bank)
            {
                var (offset, size) = bank.Data[index];
                return new BoundedReadStream(Source, BaseOffset + offset, size);
            }

            var awc = container.Awc!;
            return new BoundedReadStream(Source, awc.BaseOffset + awc.DataOffset, awc.DataSize);
        }

        public IAwcOpusPacketSource OpenOpusPackets(bool applyHeadroom)
        {
            if (container.Bank is { } bank)
            {
                var (offset, size) = bank.Data[index];
                return new RawBankOpusPacketSource(
                    Source,
                    BaseOffset + offset,
                    size,
                    entry.Channels,
                    entry.Headroom,
                    applyHeadroom,
                    entry.HeaderSamples > 0 ? entry.HeaderSamples : null);
            }

            return new MusicOpusPacketSource(container.Awc!, index, applyHeadroom);
        }
    }

    /// <summary>Seekable read-only window over a file slice without buffering the whole payload in RAM.</summary>
    private sealed class BoundedReadStream : Stream
    {
        private readonly FileStream _inner;
        private readonly long _start;
        private readonly long _length;
        private long _position;

        public BoundedReadStream(string path, long offset, long length)
        {
            _inner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _start = Math.Max(0, offset);
            long available = Math.Max(0, _inner.Length - _start);
            _length = Math.Clamp(length, 0, available);
            _inner.Seek(_start, SeekOrigin.Begin);
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long remaining = _length - _position;
            if (remaining <= 0 || count <= 0) return 0;
            int toRead = (int)Math.Min(count, remaining);
            int read = _inner.Read(buffer, offset, toRead);
            _position += read;
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            long remaining = _length - _position;
            if (remaining <= 0 || buffer.IsEmpty) return 0;
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = _inner.Read(buffer[..toRead]);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            target = Math.Clamp(target, 0, _length);
            _position = target;
            _inner.Seek(_start + _position, SeekOrigin.Begin);
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
