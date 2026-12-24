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
        bool awcTags = true,
        bool? headroomApplied = null,
        string? category = null)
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
            double headroomDb = stream.Headroom / 100.0;
            double gainDb = -headroomDb;
            tags["AWC_HEADROOM_DB"] = $"{(headroomDb >= 0 ? "+" : string.Empty)}{headroomDb.ToString("0.00", CultureInfo.InvariantCulture)} dB";
            tags["AWC_GAIN_DB"] = $"{(gainDb >= 0 ? "+" : string.Empty)}{gainDb.ToString("0.00", CultureInfo.InvariantCulture)} dB";
            tags["AWC_OPUS_GAIN_Q78"] = OggOpusWriter.HeadroomToOpusGain(stream.Headroom).ToString(CultureInfo.InvariantCulture);
            if (headroomApplied.HasValue)
            {
                tags["AWC_HEADROOM_APPLIED"] = headroomApplied.Value ? "true" : "false";
            }

            if (stream.HeaderSamples > 0)
            {
                tags["AWC_SAMPLES"] = stream.HeaderSamples.ToString(CultureInfo.InvariantCulture);
            }

            if (stream.PlayBegin > 0)
            {
                tags["AWC_PLAY_BEGIN"] = stream.PlayBegin.ToString(CultureInfo.InvariantCulture);
            }

            if (stream.PlayEnd > 0)
            {
                tags["AWC_PLAY_END"] = stream.PlayEnd.ToString(CultureInfo.InvariantCulture);
            }

            if (stream.Peak is { } peak)
            {
                tags["AWC_PEAK"] = peak.ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(category))
            {
                tags["AWC_CATEGORY"] = category;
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

    // ------------------------------------------------------------------ WAV LIST/INFO + ID3v2.3 chunk + FFmpeg tag mapping

    /// <summary>
    /// Builds a RIFF <c>LIST/INFO</c> chunk for WAV files using Latin-1 encoding (with typographic
    /// dashes/quotes normalized to ASCII) so Windows and classic WAV players never display UTF-8
    /// mojibake (such as <c>â€”</c> for em-dash). Full Unicode metadata is preserved in the
    /// companion RIFF <c>id3 </c> (ID3v2.3 UTF-16) chunk.
    /// </summary>
    public static byte[]? BuildWavInfoChunk(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null) return null;
        var infos = new List<(string FourCC, byte[] Bytes)>();
        foreach (var (key, value) in tags)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            string fourcc = key.ToUpperInvariant() switch
            {
                "TITLE" => "INAM",
                "ARTIST" => "IART",
                "ALBUM" => "IPRD",
                "TRACKNUMBER" or "TRACK" => "ITRK",
                "COMMENT" => "ICMT",
                "GENRE" => "IGNR",
                "DATE" or "YEAR" => "ICRD",
                _ => string.Empty,
            };
            if (fourcc.Length != 4) continue;
            string normalized = value
                .Replace('\u2014', '-') // em-dash
                .Replace('\u2013', '-') // en-dash
                .Replace('\u2018', '\'')
                .Replace('\u2019', '\'')
                .Replace('\u201C', '"')
                .Replace('\u201D', '"')
                .Replace("\u2026", "...");
            infos.Add((fourcc, Encoding.Latin1.GetBytes(normalized)));
        }

        if (infos.Count == 0) return null;

        int size = 12;
        foreach (var (_, bytes) in infos)
        {
            int len = bytes.Length + 1; // + NUL
            size += 8 + len + (len & 1);
        }

        byte[] buf = new byte[size];
        "LIST"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), (uint)(size - 8));
        "INFO"u8.CopyTo(buf.AsSpan(8));
        int pos = 12;
        foreach (var (fourcc, bytes) in infos)
        {
            Encoding.ASCII.GetBytes(fourcc, buf.AsSpan(pos, 4));
            int len = bytes.Length + 1;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4), (uint)len);
            pos += 8;
            bytes.CopyTo(buf, pos);
            pos += bytes.Length;
            buf[pos++] = 0; // NUL terminator
            if ((len & 1) != 0) buf[pos++] = 0; // pad to even
        }

        return buf;
    }

    /// <summary>
    /// Builds a RIFF <c>id3 </c> chunk (ID3v2.3) containing every tag in <paramref name="tags"/>
    /// (standard frames plus <c>TXXX</c> frames for <c>REPLAYGAIN_*</c>, <c>AWC_*</c>, <c>LOOP*</c>, etc.)
    /// and an optional front-cover <c>APIC</c> frame so WAV exports preserve all metadata that
    /// RIFF <c>LIST/INFO</c> cannot express.
    /// </summary>
    public static byte[]? BuildId3Chunk(IReadOnlyDictionary<string, string>? tags, string? coverArtPath = null)
    {
        bool hasTags = tags is not null && tags.Any(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value));
        bool hasCover = !string.IsNullOrEmpty(coverArtPath) && File.Exists(coverArtPath);
        if (!hasTags && !hasCover)
        {
            return null;
        }

        using var frames = new MemoryStream();
        if (tags is not null)
        {
            foreach (var (rawKey, rawVal) in tags)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || string.IsNullOrWhiteSpace(rawVal)) continue;
                string key = rawKey.Trim().ToUpperInvariant();
                if (key == "METADATA_BLOCK_PICTURE") continue;

                switch (key)
                {
                    case "TITLE":
                        WriteId3TextFrame(frames, "TIT2", rawVal);
                        break;
                    case "ARTIST":
                        WriteId3TextFrame(frames, "TPE1", rawVal);
                        break;
                    case "ALBUM":
                        WriteId3TextFrame(frames, "TALB", rawVal);
                        break;
                    case "TRACKNUMBER" or "TRACK":
                        WriteId3TextFrame(frames, "TRCK", rawVal);
                        break;
                    case "GENRE":
                        WriteId3TextFrame(frames, "TCON", rawVal);
                        break;
                    case "BPM":
                        WriteId3TextFrame(frames, "TBPM", rawVal);
                        break;
                    case "DATE" or "YEAR":
                        WriteId3TextFrame(frames, "TYER", rawVal);
                        break;
                    case "COMMENT":
                        WriteId3CommentFrame(frames, rawVal);
                        break;
                    default:
                        WriteId3TxxxFrame(frames, key, rawVal);
                        break;
                }
            }
        }

        if (hasCover)
        {
            try
            {
                byte[] img = File.ReadAllBytes(coverArtPath!);
                string mime = coverArtPath!.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
                byte[] mimeBytes = Encoding.ASCII.GetBytes(mime);
                using var apic = new MemoryStream(mimeBytes.Length + 4 + img.Length);
                apic.WriteByte(0x00); // ISO-8859-1
                apic.Write(mimeBytes);
                apic.WriteByte(0x00); // NUL after mime
                apic.WriteByte(0x03); // Front cover
                apic.WriteByte(0x00); // Empty description
                apic.Write(img);
                WriteId3Frame(frames, "APIC", apic.ToArray());
            }
            catch (IOException)
            {
                // Non-fatal if cover file cannot be read
            }
        }

        byte[] frameBytes = frames.ToArray();
        if (frameBytes.Length == 0)
        {
            return null;
        }

        int id3Size = 10 + frameBytes.Length;
        int pad = id3Size & 1;
        var chunk = new byte[8 + id3Size + pad];
        "id3 "u8.CopyTo(chunk);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)id3Size);
        "ID3"u8.CopyTo(chunk.AsSpan(8));
        chunk[11] = 3; // ID3v2.3
        chunk[12] = 0; // revision 0
        chunk[13] = 0; // flags
        int bodyLen = frameBytes.Length;
        chunk[14] = (byte)((bodyLen >> 21) & 0x7F);
        chunk[15] = (byte)((bodyLen >> 14) & 0x7F);
        chunk[16] = (byte)((bodyLen >> 7) & 0x7F);
        chunk[17] = (byte)(bodyLen & 0x7F);
        frameBytes.CopyTo(chunk, 18);
        return chunk;
    }

    /// <summary>
    /// Builds RFC 7845-compliant Ogg Opus Vorbis comment tags: strips deprecated <c>REPLAYGAIN_*</c>
    /// tags (RFC 7845 §5.2.1), sets <c>R128_TRACK_GAIN</c> relative to <c>OpusHead.output_gain</c>
    /// (<c>"0"</c> when <paramref name="headroomInHeader"/> is true so players never double-apply gain),
    /// and embeds optional front-cover art as <c>METADATA_BLOCK_PICTURE</c>.
    /// </summary>
    public static Dictionary<string, string> BuildOpusTags(
        IReadOnlyDictionary<string, string> baseTags,
        short headroom,
        bool headroomInHeader,
        string? coverArtPath = null)
    {
        var opusTags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in baseTags)
        {
            if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(v)) continue;
            if (IsReplayGainTag(k)) continue; // RFC 7845 §5.2.1: SHOULD NOT appear in OpusTags
            opusTags[k] = v;
        }

        if (headroom != 0)
        {
            opusTags["R128_TRACK_GAIN"] = headroomInHeader
                ? "0"
                : OggOpusWriter.HeadroomToOpusGain(headroom).ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrEmpty(coverArtPath))
        {
            string? pic = BuildOpusPictureTag(coverArtPath);
            if (pic is not null)
            {
                opusTags["METADATA_BLOCK_PICTURE"] = pic;
            }
        }

        return opusTags;
    }

    /// <summary>
    /// Applies ReplayGain tags for non-Opus exports (WAV/FLAC/MP3). When headroom was already baked
    /// into the decoded PCM samples, writes <c>+0.00 dB</c> for <c>REPLAYGAIN_TRACK_GAIN</c> so
    /// ReplayGain players do not double-apply the container headroom.
    /// </summary>
    public static void ApplyExportReplayGain(
        IDictionary<string, string> tags,
        AwcStream stream,
        bool headroomBakedIntoSamples,
        IEnumerable<AwcRawChunk>? fileChunks = null)
    {
        AwcLoudness.ApplyReplayGain(tags, stream, fileChunks);
        if (headroomBakedIntoSamples && stream.Headroom != 0)
        {
            tags["REPLAYGAIN_TRACK_GAIN"] = "+0.00 dB";
        }
    }

    private static bool IsReplayGainTag(string key) =>
        key.StartsWith("REPLAYGAIN_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes tag keys for FFmpeg muxers: standard tags use FFmpeg's lowercase keys (mapping
    /// <c>TRACKNUMBER</c> to <c>track</c> so MP3 writes <c>TRCK</c> and FLAC writes <c>TRACKNUMBER</c>),
    /// while custom tags (<c>REPLAYGAIN_*</c>, <c>AWC_*</c>, <c>LOOP*</c>, <c>BPM</c>) keep uppercase
    /// so ID3v2 <c>TXXX</c> frames and Vorbis comments match player expectations. For Opus, strips
    /// deprecated <c>REPLAYGAIN_*</c> tags per RFC 7845 §5.2.1.
    /// </summary>
    public static Dictionary<string, string> NormalizeForFfmpeg(
        IReadOnlyDictionary<string, string> tags,
        ExportFormat fmt = ExportFormat.Flac)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, value) in tags)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || string.IsNullOrWhiteSpace(value)) continue;
            string upper = rawKey.Trim().ToUpperInvariant();
            if (upper == "METADATA_BLOCK_PICTURE") continue;
            if (fmt == ExportFormat.Opus && IsReplayGainTag(upper)) continue;

            string key = upper switch
            {
                "TITLE" => "title",
                "ARTIST" => "artist",
                "ALBUM" => "album",
                "TRACKNUMBER" or "TRACK" => "track",
                "COMMENT" => "comment",
                "GENRE" => "genre",
                "DATE" or "YEAR" => "date",
                "BPM" => fmt == ExportFormat.Mp3 ? "TBPM" : "BPM",
                _ => upper,
            };
            result[key] = value;
        }

        return result;
    }

    private static void WriteId3TextFrame(Stream target, string frameId, string value)
    {
        byte[] utf16 = Encoding.Unicode.GetBytes(value);
        var payload = new byte[1 + 2 + utf16.Length];
        payload[0] = 0x01; // UTF-16 with BOM
        payload[1] = 0xFF;
        payload[2] = 0xFE;
        utf16.CopyTo(payload, 3);
        WriteId3Frame(target, frameId, payload);
    }

    private static void WriteId3CommentFrame(Stream target, string value)
    {
        byte[] utf16 = Encoding.Unicode.GetBytes(value);
        // encoding(1) + "eng"(3) + empty desc BOM+NUL(4) + text BOM(2) + utf16
        var payload = new byte[1 + 3 + 4 + 2 + utf16.Length];
        payload[0] = 0x01;
        payload[1] = (byte)'e';
        payload[2] = (byte)'n';
        payload[3] = (byte)'g';
        payload[4] = 0xFF;
        payload[5] = 0xFE;
        payload[6] = 0x00;
        payload[7] = 0x00;
        payload[8] = 0xFF;
        payload[9] = 0xFE;
        utf16.CopyTo(payload, 10);
        WriteId3Frame(target, "COMM", payload);
    }

    private static void WriteId3TxxxFrame(Stream target, string description, string value)
    {
        byte[] descBytes = Encoding.Unicode.GetBytes(description);
        byte[] valBytes = Encoding.Unicode.GetBytes(value);
        // encoding(1) + BOM(2) + desc + NUL(2) + BOM(2) + val
        var payload = new byte[1 + 2 + descBytes.Length + 2 + 2 + valBytes.Length];
        int p = 0;
        payload[p++] = 0x01;
        payload[p++] = 0xFF;
        payload[p++] = 0xFE;
        descBytes.CopyTo(payload, p);
        p += descBytes.Length;
        payload[p++] = 0x00;
        payload[p++] = 0x00;
        payload[p++] = 0xFF;
        payload[p++] = 0xFE;
        valBytes.CopyTo(payload, p);
        WriteId3Frame(target, "TXXX", payload);
    }

    private static void WriteId3Frame(Stream target, string frameId, byte[] payload)
    {
        Span<byte> hdr = stackalloc byte[10];
        Encoding.ASCII.GetBytes(frameId, hdr[..4]);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[4..8], (uint)payload.Length);
        hdr[8] = 0;
        hdr[9] = 0;
        target.Write(hdr);
        target.Write(payload);
    }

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
