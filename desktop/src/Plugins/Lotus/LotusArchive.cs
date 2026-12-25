using Awc.Audio;
using Awc.Core.Games;
using Awc.Plugin.Lotus.Audio;
using Awc.Plugin.Lotus.Compression;
using Awc.Plugin.Lotus.Package;
using Awc.Plugin.Lotus.Toc;

namespace Awc.Plugin.Lotus;

/// <summary>
/// Neutral <see cref="IGameDataArchive"/> over a Warframe/Soulframe <c>Cache.Windows</c> folder
/// (or a single <c>H.*.toc</c> package trio). Preserves exact <c>lotus-utils-audio</c> F/B payload
/// assembly order: tail slice for PCM/ADPCM/xWMA, head slice for Opus.
/// </summary>
public sealed class LotusArchive : IGameDataArchive
{
    private readonly LotusPackageCollection _collection;
    private readonly bool _includeDeleted;

    public string GameId => LotusPlugin.Id;

    public LotusArchive(string path, bool includeDeleted = false)
    {
        _includeDeleted = includeDeleted;
        string dir = Directory.Exists(path) ? path : Path.GetDirectoryName(Path.GetFullPath(path))!;
        _collection = new LotusPackageCollection(dir, isPostEnsmallening: true);
    }

    public IEnumerable<IAudioEntryHandle> EnumerateAudio(
        Action<double, string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var packages = _collection.Packages.Values.ToList();
        for (int p = 0; p < packages.Count; p++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pkg = packages[p];
            progress?.Invoke((p + 1) / (double)Math.Max(1, packages.Count), $"Reading {pkg.Name}…");
            if (pkg.H is null) continue;
            pkg.ReadAllTocs(_includeDeleted);

            foreach (var file in pkg.H.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!file.Name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) continue;

                IAudioEntryHandle? result = null;
                try
                {
                    if (pkg.H.RequiresOodle(file))
                    {
                        result = new LotusUnavailableHandle(pkg, file, new LotusUnavailableEntry(file.FullPath));
                    }
                    else
                    {
                        byte[] headerBytes = pkg.H.DecompressData(file);
                        var raw = LotusRawAudioHeader.Parse(headerBytes);
                        if (LotusRawAudioHeader.IsSupportedAudioKind(raw.FileType))
                        {
                            var header = new LotusAudioHeader(file.FullPath, raw)
                            {
                                RequiresOodle = CompanionRequiresOodle(pkg, file.FullPath),
                            };
                            result = new LotusEntryHandle(pkg, file, header);
                        }
                    }
                }
                catch (OodleUnavailableException)
                {
                    result = new LotusUnavailableHandle(pkg, file, new LotusUnavailableEntry(file.FullPath));
                }
                catch
                {
                    result = null;
                }

                if (result is not null)
                {
                    yield return result;
                }
            }
        }
    }

    public Stream OpenAudio(IAudioEntryHandle handle)
    {
        if (handle is LotusUnavailableHandle)
        {
            throw new OodleUnavailableException("Oodle library required to decompress this entry.");
        }
        if (handle is not LotusEntryHandle lotus)
        {
            throw new ArgumentException("Handle was not produced by this Lotus archive.", nameof(handle));
        }

        byte[] payload = AssemblePayload(lotus.Package, lotus.FileNode, lotus.Header);
        return new MemoryStream(payload, writable: false);
    }

    internal IAwcOpusPacketSource? OpenOpusPackets(IAudioEntryHandle handle)
    {
        if (handle is not LotusEntryHandle lotus || lotus.Header.Format != LotusAudioFormat.Opus)
        {
            return null;
        }

        byte[] payload = AssemblePayload(lotus.Package, lotus.FileNode, lotus.Header);
        return new LotusOpusPacketSource(
            payload,
            lotus.Header.Channels,
            lotus.Header.SampleRate,
            lotus.Header.Raw.BlockAlign);
    }

    public IReadOnlyList<AudioInfoRow> GetInfoRows(IAudioEntryHandle handle)
    {
        if (handle is LotusUnavailableHandle unavail)
        {
            return
            [
                new("Lotus", "Package", unavail.Package.Name),
                new("Lotus", "Node path", unavail.FileNode.FullPath),
                new("Lotus", "Status", "Oodle library required (configure path in Settings)"),
            ];
        }
        if (handle is not LotusEntryHandle lotus) return [];
        var raw = lotus.Header.Raw;
        var rows = new List<AudioInfoRow>
        {
            new("Lotus", "Package", lotus.Package.Name),
            new("Lotus", "Node path", lotus.FileNode.FullPath),
            new("Lotus", "Hash", Convert.ToHexString(raw.Hash)),
            new("Lotus", "File type", $"0x{raw.FileType:X}"),
            new("Lotus", "Format tag", $"0x{raw.FormatTag:X}"),
            new("Lotus", "Block align", raw.BlockAlign.ToString()),
            new("Lotus", "Samples/block", raw.SamplesPerBlock.ToString()),
            new("Lotus", "Payload bytes", raw.Size.ToString("N0")),
            new("Lotus", "Merged files", raw.MergedFileCount.ToString()),
            new("Lotus", "Compression", lotus.Package.IsPostEnsmallening ? "Post-ensmallening" : "Pre-ensmallening"),
        };
        if (lotus.Header.RequiresOodle)
        {
            rows.Add(new("Lotus", "Status", "Oodle library required (configure path in Settings)"));
        }
        return rows;
    }

    private static bool CompanionRequiresOodle(LotusPackage package, string fullPath)
    {
        if (OodleNative.IsAvailable) return false;
        var fNode = FindCompanionNode(package.F, fullPath);
        if (package.F is not null && fNode is not null && package.F.RequiresOodle(fNode))
        {
            return true;
        }
        var bNode = FindCompanionNode(package.B, fullPath);
        return package.B is not null && bNode is not null && package.B.RequiresOodle(bNode);
    }

    /// <summary>
    /// Shared F/B cache assembly matching <c>lotus-utils-audio/src/utils.rs</c>:
    /// PCM/ADPCM/xWMA reads B then F and slices the last <c>header.Size</c> bytes;
    /// Opus reads F first, appends B if needed, and slices the first <c>header.Size</c> bytes.
    /// </summary>
    public static byte[] AssemblePayload(LotusPackage package, LotusTocNode node, LotusAudioHeader header)
    {
        bool isOpus = header.Format == LotusAudioFormat.Opus;
        var fNode = FindCompanionNode(package.F, node.FullPath);
        var bNode = FindCompanionNode(package.B, node.FullPath);

        using var ms = new MemoryStream();
        if (isOpus)
        {
            if (package.F is not null && fNode is not null)
            {
                ms.Write(package.F.DecompressData(fNode));
            }
            if (package.B is not null && bNode is not null && (fNode is null || ms.Length != header.Raw.Size))
            {
                ms.Write(package.B.DecompressData(bNode));
            }
        }
        else
        {
            if (package.B is not null && bNode is not null)
            {
                ms.Write(package.B.DecompressData(bNode));
            }
            if (package.F is not null && fNode is not null)
            {
                ms.Write(package.F.DecompressData(fNode));
            }
        }

        int need = checked((int)header.Raw.Size);
        if (ms.Length < need)
        {
            throw new InvalidDataException($"Audio payload missing or incomplete in F/B caches (have {ms.Length}, need {need}).");
        }

        byte[] combined = ms.ToArray();
        return isOpus
            ? combined[..need]
            : combined[(combined.Length - need)..];
    }

    private static LotusTocNode? FindCompanionNode(CachePairReader? reader, string fullPath)
    {
        if (reader is null) return null;
        var node = reader.GetFileNode(fullPath);
        if (node is not null) return node;
        if (fullPath.Contains(".deleted", StringComparison.OrdinalIgnoreCase))
        {
            string clean = fullPath.Replace(".deleted", string.Empty, StringComparison.OrdinalIgnoreCase);
            return reader.GetFileNode(clean);
        }
        return null;
    }

    public void Dispose() => _collection.Dispose();

    private sealed class LotusEntryHandle(LotusPackage package, LotusTocNode fileNode, LotusAudioHeader header) : IAudioEntryHandle
    {
        public LotusPackage Package { get; } = package;
        public LotusTocNode FileNode { get; } = fileNode;
        public LotusAudioHeader Header { get; } = header;

        public IAudioEntry Entry => Header;
        public int Channel => 0;
        public string Source => Package.H?.TocPath ?? Package.Name;
        public long BaseOffset => FileNode.CacheOffset;
        public string Kind => "cache";
        public long PayloadSize => Header.Raw.Size;
    }

    private sealed class LotusUnavailableHandle(LotusPackage package, LotusTocNode fileNode, LotusUnavailableEntry entry) : IAudioEntryHandle
    {
        public LotusPackage Package { get; } = package;
        public LotusTocNode FileNode { get; } = fileNode;
        public IAudioEntry Entry => entry;
        public int Channel => 0;
        public string Source => Package.H?.TocPath ?? Package.Name;
        public long BaseOffset => FileNode.CacheOffset;
        public string Kind => "cache";
    }
}
