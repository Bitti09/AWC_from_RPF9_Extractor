using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;
using Awc.Core.Audio;
using Awc.Plugin.Rage.Hashing;
using Awc.Core;

namespace Awc.Plugin.Rage.Containers;

/// <summary>
/// Speech AWC container (low flag byte 0x02): holds many individual mono Opus lines (DJ intros/outros/links).
/// </summary>
public sealed class SpeechFile
{
    public const byte SpeechFlags = 0x02;
    private const byte FormatTag = 0x76;
    private const byte DataTag = 0x55;
    private const int UnitSize = 0x800;
    private const long MaxGap = 40L << 20;

    public string FilePath { get; }
    public long BaseOffset { get; }
    public long Size { get; private set; }
    public string Name { get; }
    public List<AwcStream> Streams { get; } = [];

    private readonly List<(int Offset, int Size)> _data = [];

    public SpeechFile(string path, long baseOffset = 0, long? length = null, string? name = null)
    {
        FilePath = path;
        BaseOffset = baseOffset;
        Name = name ?? Path.GetFileName(path);
        long total = new FileInfo(path).Length;
        Size = length.HasValue ? Math.Min(length.Value, total - baseOffset) : (total - baseOffset);

        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        f.Seek(baseOffset, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[16];
        if (AwcFile.ReadExact(f, hdr) < 16 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            throw new AwcError("Not an AWC container.");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..6]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..8]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        uint end = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);

        if (version != 1
            || (flags & 0xFF) != SpeechFlags
            || count is < 1 or > 20_000
            || end < 16 + 4 * count
            || end > (uint)Math.Min(Size, 4L << 20))
        {
            throw new AwcError("Invalid speech AWC header.");
        }

        var head = new byte[end];
        f.Seek(baseOffset, SeekOrigin.Begin);
        if (AwcFile.ReadExact(f, head) < (int)end)
        {
            throw new AwcError("Truncated speech AWC header.");
        }

        int at = 16 + 4 * (int)count;
        long totalChunks = 0;
        var entries = new uint[count];
        for (int i = 0; i < count; i++)
        {
            entries[i] = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(16 + 4 * i, 4));
            totalChunks += entries[i] >> 29;
        }

        if (at + 8 * totalChunks != end)
        {
            throw new AwcError("Speech AWC chunk table size mismatch.");
        }

        long stop = end;
        var formBuf = new byte[64];
        for (int n = 0; n < count; n++)
        {
            uint entry = entries[n];
            int chunkCount = (int)(entry >> 29);
            (int Offset, int Size)? fmtChunk = null;
            (int Offset, int Size)? dataChunk = null;
            var streamChunks = new List<AwcChunk>(chunkCount);

            for (int k = 0; k < chunkCount; k++)
            {
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(at, 8));
                int offset = (int)(v & 0x0FFFFFFF);
                int size = (int)((v >> 28) & 0x0FFFFFFF);
                byte tag = (byte)(v >> 56);
                if (offset + size > Size)
                {
                    throw new AwcError("Speech chunk out of range.");
                }

                streamChunks.Add(AwcChunk.Decode(v));
                if (tag == FormatTag) fmtChunk = (offset, size);
                else if (tag == DataTag) dataChunk = (offset, size);

                stop = Math.Max(stop, offset + size);
                at += 8;
            }

            if (!fmtChunk.HasValue || !dataChunk.HasValue || fmtChunk.Value.Size < 20)
            {
                throw new AwcError("Missing speech format/data chunk.");
            }

            if (formBuf.Length < fmtChunk.Value.Size)
            {
                formBuf = new byte[fmtChunk.Value.Size];
            }

            f.Seek(baseOffset + fmtChunk.Value.Offset, SeekOrigin.Begin);
            if (AwcFile.ReadExact(f, formBuf.AsSpan(0, fmtChunk.Value.Size)) < 20)
            {
                throw new AwcError("Truncated speech format chunk.");
            }

            // 0x76 in all three documented forms (20/24/32 bytes); the codec id comes from 0x1C
            // for the 32-byte form and from 0x13 (0x00 = Opus) for the smaller ones.
            var format = AwcFormatInfo.Parse(formBuf.AsSpan(0, fmtChunk.Value.Size));
            if (format.Codec != RageConstants.OpusCodecId || format.SampleRate < 8000)
            {
                throw new AwcError($"Unsupported speech codec 0x{format.Codec:X2}.");
            }

            var st = new AwcStream(n, entry & Joaat.StreamIdMask, format.SampleRate, format.Codec)
            {
                Headroom = format.Headroom,
                HeaderSamples = format.SampleCount,
                EstimatedSeconds = format.SampleCount / (double)format.SampleRate,
            };
            if (format.Channels is 1 or 2)
            {
                st.OpusChannels = format.Channels;
                st.DeclaredChannels = format.Channels;
            }
            else
            {
                st.OpusChannels = 1;
            }

            st.Format = format;
            st._chunks.AddRange(streamChunks);
            Streams.Add(st);
            _data.Add(dataChunk.Value);
        }

        Size = stop;
    }

    public void Feed(
        IReadOnlyDictionary<int, OggOpusWriter> writers,
        Action<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var f = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        int done = 0;
        foreach (var (index, writer) in writers.OrderBy(kv => kv.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (offset, size) = _data[index];
            var data = new byte[size];
            f.Seek(BaseOffset + offset, SeekOrigin.Begin);
            int got = AwcFile.ReadExact(f, data);

            for (int unit = 0; unit < got; unit += UnitSize)
            {
                var block = data.AsSpan(unit, Math.Min(UnitSize, got - unit));
                int p = 0;
                while (p + 2 <= block.Length)
                {
                    ushort n = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(p, 2));
                    if (n == 0 || p + 2 + n > block.Length)
                    {
                        break;
                    }

                    writer.Add(block.Slice(p + 2, n));
                    p += 2 + n;
                }
            }

            done++;
            progress?.Invoke(done / (double)writers.Count);
        }
    }

    public void Extract(
        IReadOnlyDictionary<int, (string OutputPath, IReadOnlyDictionary<string, string>? Tags)> targets,
        Action<double>? progress = null,
        bool applyHeadroom = true,
        CancellationToken cancellationToken = default)
    {
        var writers = new Dictionary<int, OggOpusWriter>();
        var files = new List<FileStream>();
        var createdPaths = new List<string>();
        try
        {
            foreach (var (idx, (outPath, tags)) in targets)
            {
                if (idx < 0 || idx >= Streams.Count) continue;
                var streamInfo = Streams[idx];
                short gainQ78 = applyHeadroom ? OggOpusWriter.HeadroomToOpusGain(streamInfo.Headroom) : (short)0;
                Directory.CreateDirectory(Path.GetDirectoryName(outPath) ?? ".");
                var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
                files.Add(fs);
                createdPaths.Add(outPath);
                // Speech 0x76 declares the exact length and play range: play_begin becomes extra
                // pre-skip (sample-exact start), the declared count / play_end the final granule.
                int preSkip = AwcConstants.OpusPreSkip + AwcFile.PlayBeginPreSkip(streamInfo);
                var writer = new OggOpusWriter(fs, streamInfo.Id, streamInfo.SampleRate, tags: tags, outputGain: gainQ78, leaveOpen: true, preSkip: preSkip)
                {
                    FinalGranule = AwcFile.DeclaredFinalGranule(streamInfo, preSkip),
                };
                writers[idx] = writer;
            }

            Feed(writers, progress, cancellationToken);

            foreach (var w in writers.Values)
            {
                w.Dispose();
            }
        }
        catch
        {
            foreach (var fs in files) { try { fs.Dispose(); } catch { } }
            foreach (var p in createdPaths) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
            throw;
        }
        finally
        {
            foreach (var fs in files) { try { fs.Dispose(); } catch { } }
        }
    }

    public List<byte[]> ReadPackets(int streamIndex)
    {
        var packets = new List<byte[]>();
        if (streamIndex < 0 || streamIndex >= _data.Count)
        {
            return packets;
        }

        using var f = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var (offset, size) = _data[streamIndex];
        var data = new byte[size];
        f.Seek(BaseOffset + offset, SeekOrigin.Begin);
        int got = AwcFile.ReadExact(f, data);

        for (int unit = 0; unit < got; unit += UnitSize)
        {
            var block = data.AsSpan(unit, Math.Min(UnitSize, got - unit));
            int p = 0;
            while (p + 2 <= block.Length)
            {
                ushort n = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(p, 2));
                if (n == 0 || p + 2 + n > block.Length) break;
                packets.Add(block.Slice(p + 2, n).ToArray());
                p += 2 + n;
            }
        }

        return packets;
    }

    public static AwcItem ToItem(SpeechFile speech, int ordinal) => new()
    {
        Kind = "speech",
        Ordinal = ordinal,
        Name = speech.Name,
        Path = speech.FilePath,
        BaseOffset = speech.BaseOffset,
        Length = speech.Size,
        Blocks = 0,
        Streams = speech.Streams.Select(s => new AwcStreamInfo
        {
            Index = s.Index,
            Id = s.Id,
            Codec = s.Codec,
            Channels = 1,
            SampleRate = s.SampleRate,
            Seconds = Math.Round(s.EstimatedSeconds, 2),
            Headroom = s.Headroom,
        }).ToList(),
    };

    public static List<AwcItem> FindBetweenMusic(
        string archivePath,
        IEnumerable<AwcItem> items,
        long low,
        long high,
        CancellationToken cancellationToken = default)
    {
        var music = items.Where(i => i.BaseOffset >= low && i.BaseOffset <= high).OrderBy(i => i.BaseOffset).ToList();
        var results = new List<AwcItem>();
        string baseName = Path.GetFileNameWithoutExtension(archivePath);
        ReadOnlySpan<byte> adat = "ADAT"u8;

        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        for (int i = 0; i < music.Count - 1; i++)
        {
            long start = music[i].BaseOffset + (music[i].Length ?? 0);
            long end = music[i + 1].BaseOffset;
            long gap = end - start;
            if (gap is < 16 or > MaxGap)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var block = new byte[gap];
            fs.Seek(start, SeekOrigin.Begin);
            int got = AwcFile.ReadExact(fs, block);
            var span = block.AsSpan(0, got);

            int number = music[i].Ordinal;
            int at = span.IndexOf(adat);
            while (at >= 0)
            {
                number++;
                SpeechFile? speech = null;
                try
                {
                    speech = new SpeechFile(archivePath, start + at, got - at, $"{baseName}_{number}_at_{start + at:X16}");
                }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException)
                {
                    int next = at + 4;
                    if (next >= got) break;
                    int sub = span[next..].IndexOf(adat);
                    at = sub == -1 ? -1 : next + sub;
                    continue;
                }

                results.Add(ToItem(speech, number));
                int advance = at + (int)Math.Max(4, speech.Size);
                if (advance >= got) break;
                int found = span[advance..].IndexOf(adat);
                at = found == -1 ? -1 : advance + found;
            }
        }

        return results;
    }

    public static Dictionary<uint, (string Kind, string Song, int Number)> ResolveLineNames(
        IEnumerable<uint> ids,
        IEnumerable<string> titles)
    {
        var want = new Dictionary<uint, uint>();
        foreach (uint id in ids)
        {
            want[id & Joaat.StreamIdMask] = id;
        }

        var found = new Dictionary<uint, (string Kind, string Song, int Number)>();
        if (want.Count == 0)
        {
            return found;
        }

        var nums99 = Enumerable.Range(1, 99).Select(n => (n, Encoding.ASCII.GetBytes($"{n:D2}"))).ToArray();
        var nums15 = nums99[..15];

        foreach (string kind in new[] { "intro", "outro", "to_ads", "to_news" })
        {
            uint h0 = Joaat.Update(0, Encoding.ASCII.GetBytes($"dj_{kind}_"));
            foreach (var (n, nb) in nums99)
            {
                uint key = Joaat.Finish(Joaat.Update(h0, nb)) & Joaat.StreamIdMask;
                if (want.TryGetValue(key, out uint orig))
                {
                    found.TryAdd(orig, (kind, string.Empty, n));
                }
            }
        }

        uint hIntro = Joaat.Update(0, "dj_intro_"u8);
        uint hOutro = Joaat.Update(0, "dj_outro_"u8);
        foreach (string song in titles.Select(t => t.ToLowerInvariant()).Distinct(StringComparer.Ordinal))
        {
            byte[] sb = Encoding.Latin1.GetBytes(song + "_");
            foreach (var (kind, h0) in new[] { ("intro", hIntro), ("outro", hOutro) })
            {
                uint h1 = Joaat.Update(h0, sb);
                foreach (var (n, nb) in nums15)
                {
                    uint key = Joaat.Finish(Joaat.Update(h1, nb)) & Joaat.StreamIdMask;
                    if (want.TryGetValue(key, out uint orig))
                    {
                        found.TryAdd(orig, (kind, song, n));
                    }
                }
            }
        }

        return found;
    }
}
