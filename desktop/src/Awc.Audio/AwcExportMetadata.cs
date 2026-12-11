using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Awc.Core.Containers;

namespace Awc.Audio;

/// <summary>
/// Full metadata export (plan section 5): TITLE / ARTIST / ALBUM / TRACKNUMBER, chapters from the
/// 0xBD markers, WAV <c>cue </c> + <c>LIST</c>/<c>adtl</c> labels, the <c>smpl</c> loop chunk,
/// LOOPSTART / LOOPLENGTH, REPLAYGAIN, the AWC_* traceability tags, the beat-marker BPM, the
/// station logo as METADATA_BLOCK_PICTURE, and the optional <c>*.awc.json</c> sidecar with every
/// parsed field.
/// </summary>
public static class AwcExportMetadata
{
    // ------------------------------------------------------------------ tags

    /// <summary>
    /// Builds the tag set for one stream: the name tags from the name store / radio index, the
    /// loop tags, ReplayGain and the AWC_* traceability tags.
    /// </summary>
    public static Dictionary<string, string> BuildTags(
        string? title,
        string? artist,
        string? album,
        int? trackNumber,
        AwcStream stream,
        IReadOnlyList<AwcMarker>? markers = null,
        bool loopTags = true,
        bool replayGain = true,
        bool awcTags = true)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(title)) tags["TITLE"] = title;
        if (!string.IsNullOrWhiteSpace(artist)) tags["ARTIST"] = artist;
        if (!string.IsNullOrWhiteSpace(album)) tags["ALBUM"] = album;
        if (trackNumber is { } n and > 0) tags["TRACKNUMBER"] = n.ToString(CultureInfo.InvariantCulture);

        if (replayGain)
        {
            AwcLoudness.ApplyReplayGain(tags, stream);
        }

        if (loopTags && stream.LoopEnd > stream.LoopBegin)
        {
            tags["LOOPSTART"] = stream.LoopBegin.ToString(CultureInfo.InvariantCulture);
            tags["LOOPLENGTH"] = (stream.LoopEnd - stream.LoopBegin).ToString(CultureInfo.InvariantCulture);
        }
        else if (loopTags && stream.LoopPoint > 0)
        {
            tags["LOOPSTART"] = stream.LoopPoint.ToString(CultureInfo.InvariantCulture);
        }

        if (awcTags)
        {
            tags["AWC_STREAM_ID"] = $"{stream.Id:X8}";
            tags["AWC_CODEC"] = stream.CodecName;
            tags["AWC_CHANNELS"] = stream.OpusChannels.ToString(CultureInfo.InvariantCulture);
            tags["AWC_SAMPLE_RATE"] = stream.SampleRate.ToString(CultureInfo.InvariantCulture);
            tags["AWC_HEADROOM"] = stream.Headroom.ToString(CultureInfo.InvariantCulture);
            if (stream.Peak is { } peak)
            {
                tags["AWC_PEAK"] = peak.ToString(CultureInfo.InvariantCulture);
            }

            string? bpm = markers is null ? null : BeatMarkersBpm(markers);
            if (bpm is not null)
            {
                tags["BPM"] = bpm;
            }
        }

        foreach (var (key, value) in tags.ToArray())
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                tags.Remove(key);
            }
        }

        return tags;
    }

    /// <summary>
    /// Beats per minute computed from consecutive <c>beat</c> markers (the median interval is one
    /// beat at 48 kHz), or null with fewer than two beat markers.
    /// </summary>
    public static string? BeatMarkersBpm(IReadOnlyList<AwcMarker> markers)
    {
        var beats = markers.Where(m => m.NameHash == AwcMarker.BeatHash)
            .Select(m => (double)m.SampleOffset)
            .OrderBy(x => x)
            .ToList();
        if (beats.Count < 2)
        {
            return null;
        }

        var gaps = new List<double>(beats.Count - 1);
        for (int i = 1; i < beats.Count; i++)
        {
            if (beats[i] > beats[i - 1]) gaps.Add(beats[i] - beats[i - 1]);
        }

        if (gaps.Count == 0)
        {
            return null;
        }

        gaps.Sort();
        double median = gaps[gaps.Count / 2];
        if (median <= 0)
        {
            return null;
        }

        double bpm = 60.0 * 48000.0 / median;
        return Math.Round(bpm, 2).ToString("0.##", CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ chapters

    /// <summary>
    /// Chapters from the 0xBD markers (plan section 5): one per trackid cue, the intro / outro
    /// points, the paired regions and the DJ windows. Returns null when nothing to write.
    /// </summary>
    public static List<FfmpegLocator.FfmpegChapter>? BuildChapters(
        IReadOnlyList<AwcMarker> markers,
        IReadOnlyList<AwcCue> cues,
        IReadOnlyList<(uint StartSample, uint EndSample)> regions,
        double totalSeconds,
        Func<int, string>? cueLabel = null)
    {
        var points = new List<(double Seconds, string Title)>();
        foreach (var cue in cues)
        {
            string label = cueLabel?.Invoke(cue.TrackId) ?? $"Track {cue.TrackId}";
            points.Add((cue.Seconds, label));
        }

        foreach (var marker in markers)
        {
            double s = marker.SampleOffset / 48000.0;
            switch (marker.Name)
            {
                case "intro": points.Add((s, "intro")); break;
                case "outro": points.Add((s, "outro")); break;
            }
        }

        foreach (var (start, end) in regions)
        {
            points.Add((start / 48000.0, "region start"));
            if (end > start)
            {
                points.Add((end / 48000.0, "region end"));
            }
        }

        var ordered = points.OrderBy(p => p.Seconds).ToList();
        // Two markers on the same sample produce one chapter (the first label wins).
        var merged = new List<(double Seconds, string Title)>(ordered.Count);
        foreach (var p in ordered)
        {
            if (merged.Count > 0 && Math.Abs(merged[^1].Seconds - p.Seconds) < 1e-9)
            {
                continue;
            }

            merged.Add(p);
        }

        if (merged.Count == 0)
        {
            return null;
        }

        var chapters = new List<FfmpegLocator.FfmpegChapter>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            double end = i + 1 < merged.Count ? merged[i + 1].Seconds : Math.Max(totalSeconds, merged[i].Seconds);
            if (end <= merged[i].Seconds) continue;
            chapters.Add(new FfmpegLocator.FfmpegChapter(merged[i].Seconds, end, merged[i].Title));
        }

        return chapters;
    }

    // ------------------------------------------------------------------ WAV cue / smpl chunks

    /// <summary>
    /// RIFF <c>cue </c> chunk for the marker points (sample positions at the WAV's rate), plus the
    /// matching <c>LIST</c>/<c>adtl</c> labels. Returns null when there are no cues.
    /// </summary>
    public static byte[]? BuildCueChunks(
        IReadOnlyList<(double Seconds, string Label)> cues,
        int sampleRate)
    {
        if (cues.Count == 0)
        {
            return null;
        }

        // 'cue ' chunk: u32 count + per cue: id, position, 'data', chunkStart, blockStart, offset.
        int cueSize = 4 + 24 * cues.Count;
        var adtlEntries = new List<byte[]>();
        for (int i = 0; i < cues.Count; i++)
        {
            string label = cues[i].Label;
            int len = Encoding.UTF8.GetByteCount(label) + 1; // text + NUL
            var entry = new byte[12 + len + (len & 1)];      // 'labl' + size + id + text
            "labl"u8.CopyTo(entry);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(4), (uint)(4 + len));
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(8), (uint)(i + 1));
            Encoding.UTF8.GetBytes(label, entry.AsSpan(12));
            adtlEntries.Add(entry);
        }

        int adtlSize = 4 + adtlEntries.Sum(e => e.Length);
        var buf = new byte[8 + cueSize + 8 + adtlSize];
        int at = 0;
        "cue "u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)cueSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8), (uint)cues.Count);
        at = 12;
        for (int i = 0; i < cues.Count; i++)
        {
            uint position = (uint)Math.Clamp((long)Math.Round(cues[i].Seconds * sampleRate), 0, int.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at), (uint)(i + 1));       // dwIdentifier
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at + 4), position);        // dwPosition
            "data"u8.CopyTo(buf.AsSpan(at + 8));                                           // fccChunk
            // dwChunkStart / dwBlockStart / dwSampleOffset stay 0 (uncompressed WAV)
            at += 24;
        }

        "LIST"u8.CopyTo(buf.AsSpan(at));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at + 4), (uint)adtlSize);
        "adtl"u8.CopyTo(buf.AsSpan(at + 8));
        at += 12;
        foreach (var entry in adtlEntries)
        {
            entry.CopyTo(buf, at);
            at += entry.Length;
        }

        return buf;
    }

    /// <summary>
    /// RIFF <c>smpl</c> chunk for the 0x76 loop points (one forward loop, sample positions at the
    /// WAV's rate). Returns null when the stream has no loop.
    /// </summary>
    public static byte[]? BuildSmplChunk(AwcStream stream, int sampleRate)
    {
        uint begin = stream.LoopBegin > 0 || stream.LoopEnd > 0
            ? stream.LoopBegin
            : stream.LoopPoint;
        uint end = stream.LoopEnd > stream.LoopBegin
            ? stream.LoopEnd
            : stream.LoopPoint;
        if (end <= begin)
        {
            return null;
        }

        var buf = new byte[8 + 36 + 24];
        "smpl"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 36 + 24);
        // manufacturer, product, sample period, MIDI unity note, pitch fraction, SMPTE format, offset
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), (uint)(1_000_000_000 / Math.Max(1, sampleRate)));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), 60);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32), 1); // numSampleLoops
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36), 0); // samplerData
        int loop = 44;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(loop), 0);      // cue identifier
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(loop + 4), 0);  // forward loop
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(loop + 8), begin);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(loop + 12), end); // inclusive end
        // fraction / playCount (infinite) stay 0
        return buf;
    }

    // ------------------------------------------------------------------ station logo picture

    /// <summary>
    /// METADATA_BLOCK_PICTURE vorbis comment (base64 FLAC picture block, front cover) for Opus
    /// exports of the station logo, or null without a usable PNG/JPEG.
    /// </summary>
    public static string? BuildOpusPictureTag(string? coverPath)
    {
        if (string.IsNullOrEmpty(coverPath) || !File.Exists(coverPath))
        {
            return null;
        }

        try
        {
            byte[] image = File.ReadAllBytes(coverPath);
            string mime = coverPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            using var ms = new MemoryStream();
            WriteUint32(ms, 3);                       // picture type: front cover
            WriteUint32(ms, (uint)mime.Length);
            WriteBytes(ms, Encoding.ASCII.GetBytes(mime));
            WriteUint32(ms, 0);                       // no description
            WriteUint32(ms, 0);                       // width (unknown)
            WriteUint32(ms, 0);                       // height
            WriteUint32(ms, 24);                      // depth
            WriteUint32(ms, 0);                       // colors
            WriteUint32(ms, (uint)image.Length);
            WriteBytes(ms, image);
            return Convert.ToBase64String(ms.ToArray());
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void WriteUint32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteBytes(Stream s, byte[] data) => s.Write(data);

    // ------------------------------------------------------------------ sidecar

    /// <summary>
    /// Writes the optional <c>*.awc.json</c> sidecar with every parsed field of the container and
    /// the stream (plan section 5) for full traceability.
    /// </summary>
    public static void WriteSidecar(
        string sidecarPath,
        AwcFile? awc,
        AwcBankFile? bank,
        int streamIndex,
        IReadOnlyDictionary<string, string> tags,
        string outputFileName)
    {
        var st = awc is not null && streamIndex < awc.Streams.Count ? awc.Streams[streamIndex]
            : bank is not null && streamIndex < bank.Streams.Count ? bank.Streams[streamIndex]
            : null;
        if (st is null)
        {
            return;
        }

        var container = awc is not null ? (object)awc : bank!;
        var doc = new Dictionary<string, object?>
        {
            ["file"] = outputFileName,
            ["container"] = new Dictionary<string, object?>
            {
                ["path"] = container is AwcFile a ? a.FilePath : ((AwcBankFile)container).FilePath,
                ["base_offset"] = container is AwcFile a2 ? a2.BaseOffset : ((AwcBankFile)container).BaseOffset,
                ["size"] = container is AwcFile a3 ? a3.Size : ((AwcBankFile)container).Size,
                ["kind"] = awc is not null ? "music" : "bank",
                ["header_length"] = awc?.Header?.HeaderLength ?? bank?.Header?.HeaderLength,
                ["flags"] = awc?.Header?.Flags ?? bank?.Flags,
                ["extra_word"] = awc?.Header?.ExtraWord,
            },
            ["stream"] = new Dictionary<string, object?>
            {
                ["index"] = st.Index,
                ["id"] = $"{st.Id:X8}",
                ["codec"] = st.CodecName,
                ["codec_id"] = st.Codec,
                ["channels"] = st.OpusChannels,
                ["declared_channels"] = st.DeclaredChannels,
                ["sample_rate"] = st.SampleRate,
                ["samples"] = st.HeaderSamples,
                ["headroom"] = st.Headroom,
                ["loop_point"] = st.LoopPoint,
                ["loop_begin"] = st.LoopBegin,
                ["loop_end"] = st.LoopEnd,
                ["play_begin"] = st.PlayBegin,
                ["play_end"] = st.PlayEnd,
                ["peak"] = st.Peak,
                ["estimated_seconds"] = st.EstimatedSeconds,
            },
            ["chunks"] = st.Chunks.Select(c => new Dictionary<string, object?>
            {
                ["type"] = $"0x{c.Type:X2}",
                ["offset"] = c.Offset,
                ["size"] = c.Size,
            }).ToList(),
            ["raw_chunks"] = st.RawChunks.Select(c => new Dictionary<string, object?>
            {
                ["type"] = $"0x{c.Type:X2}",
                ["size"] = c.Data.Length,
                ["hex"] = Convert.ToHexString(c.Data.AsSpan(0, Math.Min(c.Data.Length, 256))).ToLowerInvariant(),
            }).ToList(),
            ["seek_table"] = st.SeekTableChunk,
            ["markers"] = awc?.Markers.Select(m => new Dictionary<string, object?>
            {
                ["name"] = m.Name ?? $"0x{m.NameHash:X8}",
                ["value"] = m.Value,
                ["sample"] = m.SampleOffset,
                ["seconds"] = Math.Round(m.SampleOffset / 48000.0, 4),
            }).ToList(),
            ["regions"] = awc?.Regions.Select(r => new Dictionary<string, object?>
            {
                ["start"] = r.StartSample,
                ["end"] = r.EndSample,
            }).ToList(),
            ["tags"] = tags,
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(sidecarPath))!);
        File.WriteAllText(sidecarPath, JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        }));
    }
}
