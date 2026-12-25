using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Awc.Audio;
using Awc.Plugin.Rage.Containers;
using Xunit;
using Awc.Core.Audio;
using Awc.Plugin.Rage.Audio;

namespace Awc.Tests;

/// <summary>Metadata tests (plan section 5 / 7.2): tag set, chapters, WAV cue/smpl chunks,
/// the Opus picture tag and the JSON sidecar.</summary>
public sealed class AwcMetadataTests
{
    private static AwcStream StreamWith(short headroom = -320, ushort loopBegin = 4800, ushort loopEnd = 19200, ushort loopPoint = 0)
    {
        var d = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(d, 48000);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), loopPoint);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), 48000);
        BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(10), headroom);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(12), loopBegin);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(14), loopEnd);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x14), BitConverter.SingleToUInt32Bits(0.891f));
        var st = new AwcStream(0, 0x010CD333, 48000, 0x0B) { Headroom = headroom, HeaderSamples = 48000 };
        st.Format = AwcFormatInfo.Parse(d);
        return st;
    }

    [Fact]
    public void BuildTags_WritesNames_Loop_ReplayGain_AndAwcTrace()
    {
        var st = StreamWith();
        var markers = new List<AwcMarker>
        {
            new(AwcMarker.BeatHash, "beat", 0f, 960),
            new(AwcMarker.BeatHash, "beat", 0f, 960 + 24000), // 0.5 s per beat = 120 BPM
        };

        var tags = AwcExportMetadata.BuildTags("Song", "Artist", "Album", 7, st, markers,
            headroomApplied: true, category: "Jingles");

        Assert.Equal("Song", tags["TITLE"]);
        Assert.Equal("Artist", tags["ARTIST"]);
        Assert.Equal("Album", tags["ALBUM"]);
        Assert.Equal("7", tags["TRACKNUMBER"]);
        Assert.Equal("4800", tags["LOOPSTART"]);
        Assert.Equal("14400", tags["LOOPLENGTH"]);
        Assert.Equal("+3.20 dB", tags["REPLAYGAIN_TRACK_GAIN"]);
        Assert.Equal("0.891", tags["REPLAYGAIN_TRACK_PEAK"]);
        Assert.Equal("010CD333", tags["AWC_STREAM_ID"]);
        Assert.Equal("Opus", tags["AWC_CODEC"]);
        Assert.Equal("2", tags["AWC_CHANNELS"]);
        Assert.Equal("48000", tags["AWC_SAMPLE_RATE"]);
        Assert.Equal("-320", tags["AWC_HEADROOM"]);
        Assert.Equal("-3.20 dB", tags["AWC_HEADROOM_DB"]);
        Assert.Equal("+3.20 dB", tags["AWC_GAIN_DB"]);
        Assert.Equal(OggOpusWriter.HeadroomToOpusGain(-320).ToString(), tags["AWC_OPUS_GAIN_Q78"]);
        Assert.Equal("true", tags["AWC_HEADROOM_APPLIED"]);
        Assert.Equal("48000", tags["AWC_SAMPLES"]);
        Assert.Equal("Jingles", tags["AWC_CATEGORY"]);
        Assert.Equal("120", tags["BPM"]);

        // Without a loop, LOOPSTART falls back to the loop point; nothing is written when absent.
        var noLoop = StreamWith(loopBegin: 0, loopEnd: 0, loopPoint: 9600);
        var tags2 = AwcExportMetadata.BuildTags(null, null, null, null, noLoop);
        Assert.Equal("9600", tags2["LOOPSTART"]);
        Assert.False(tags2.ContainsKey("TITLE"));
        Assert.False(tags2.ContainsKey("TRACKNUMBER"));
    }

    [Fact]
    public void BuildChapters_TrackidIntroOutroRegions()
    {
        var markers = new List<AwcMarker>
        {
            new(AwcMarker.IntroHash, "intro", 0f, 0),
            new(0x55AA0000, null, 0f, 0),
        };
        var cues = new List<AwcCue> { new(2.0, 3), new(6.0, 4) };
        var regions = new List<(uint, uint)> { (48000u, 96000u) }; // 1 s .. 2 s

        var chapters = AwcExportMetadata.BuildChapters(markers, cues, regions, totalSeconds: 10.0,
            cueLabel: id => $"Track {id}")!;

        // Sorted points: intro 0s, region 1s, region end 2s (zero length, dropped), Track 3 2s,
        // Track 4 6s → four chapters; the last one runs to the total length.
        Assert.Equal(4, chapters.Count);
        Assert.Equal(("intro", 0.0, 1.0), (chapters[0].Title, chapters[0].StartSeconds, chapters[0].EndSeconds));
        Assert.Equal(("region start", 1.0, 2.0), (chapters[1].Title, chapters[1].StartSeconds, chapters[1].EndSeconds));
        Assert.Equal(("Track 3", 2.0, 6.0), (chapters[2].Title, chapters[2].StartSeconds, chapters[2].EndSeconds));
        Assert.Equal(("Track 4", 6.0, 10.0), (chapters[3].Title, chapters[3].StartSeconds, chapters[3].EndSeconds));
    }

    [Fact]
    public void CueAndSmplChunks_HaveTheRiffLayout()
    {
        var cue = AwcExportMetadata.BuildCueChunks([(0.5, "Track 1"), (1.5, "outro")], 48000);
        Assert.NotNull(cue);
        Assert.Equal("cue "u8, cue!.AsSpan(0, 4).ToArray());
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(cue.AsSpan(8)));
        // First cue: id 1, position 24000 samples.
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(cue.AsSpan(12)));
        Assert.Equal(24000u, BinaryPrimitives.ReadUInt32LittleEndian(cue.AsSpan(16)));
        Assert.Equal("LIST"u8, cue.AsSpan(12 + 48, 4).ToArray());
        Assert.Equal("adtl"u8, cue.AsSpan(12 + 48 + 8, 4).ToArray());
        Assert.Equal("labl"u8, cue.AsSpan(12 + 48 + 12, 4).ToArray());
        // First label text ('labl' + size + id + text).
        string label1 = Encoding.UTF8.GetString(cue.AsSpan(12 + 48 + 24, 7));
        Assert.Equal("Track 1", label1);

        var st = StreamWith();
        var smpl = AwcExportMetadata.BuildSmplChunk(st, 48000);
        Assert.NotNull(smpl);
        Assert.Equal("smpl"u8, smpl!.AsSpan(0, 4).ToArray());
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(smpl.AsSpan(32))); // one loop
        Assert.Equal(4800u, BinaryPrimitives.ReadUInt32LittleEndian(smpl.AsSpan(44 + 8)));  // loop start
        Assert.Equal(19200u, BinaryPrimitives.ReadUInt32LittleEndian(smpl.AsSpan(44 + 12))); // loop end

        // A stream without a loop point writes no smpl chunk.
        var noLoop = StreamWith(loopBegin: 0, loopEnd: 0);
        Assert.Null(AwcExportMetadata.BuildSmplChunk(noLoop, 48000));
    }

    [Fact]
    public void OpusPictureTag_IsBase64FlacPictureBlock()
    {
        string png = Path.Combine(Path.GetTempPath(), $"awc_cover_{Guid.NewGuid():N}.png");
        File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        try
        {
            string? tag = AwcExportMetadata.BuildOpusPictureTag(png);
            Assert.NotNull(tag);
            var block = Convert.FromBase64String(tag!);
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(block)); // front cover
            Assert.Equal(9u, BinaryPrimitives.ReadUInt32BigEndian(block.AsSpan(4))); // mime length
            Assert.Equal("image/png", Encoding.ASCII.GetString(block.AsSpan(8, 9)));
        }
        finally
        {
            File.Delete(png);
        }

        Assert.Null(AwcExportMetadata.BuildOpusPictureTag(null));
        Assert.Null(AwcExportMetadata.BuildOpusPictureTag(@"Z:\does\not\exist.png"));
    }

    [Fact]
    public void Sidecar_WritesEveryParsedField()
    {
        var p1 = new byte[] { 0x0C, 1, 2, 3, 4, 5, 6, 7, 8 };
        var block = new byte[0x1000];
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(0), 0xFFFFFFFF);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(12), 2 * 960 * 2);
        p1.CopyTo(block, 0x800 + 2);

        // Reuse the reader test's fixture builder through a minimal music container.
        int headSize = 0x10 + 2 + 8 + 4 + 8 * 3;
        var fmt48 = new byte[12 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(fmt48, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt48.AsSpan(4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt48.AsSpan(8), 1);
        var e = fmt48.AsSpan(12, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(e, 0x010CD333);
        BinaryPrimitives.WriteUInt32LittleEndian(e[4..], 3840);
        BinaryPrimitives.WriteUInt16LittleEndian(e[10..], 48000);
        e[12] = 0x0B;
        e[13] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(e[14..], 0xFFFF);

        var marker = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(marker, AwcMarker.BeatHash);
        BinaryPrimitives.WriteUInt32LittleEndian(marker.AsSpan(8), 960);

        int dataOff = headSize + fmt48.Length + 16;
        var head = new byte[headSize];
        "ADAT"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), 0x0025);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), (uint)headSize);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(0x10), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x12), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x1A), 0x010CD333 | (3u << 29));
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x1E), (0x48UL << 56) | ((ulong)fmt48.Length << 28) | (uint)headSize);
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x26), (0xBDUL << 56) | (16UL << 28) | (uint)(headSize + fmt48.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(0x2E), (0x55UL << 56) | ((ulong)block.Length << 28) | (uint)dataOff);

        var all = new byte[dataOff + block.Length];
        head.CopyTo(all, 0);
        fmt48.CopyTo(all, headSize);
        marker.CopyTo(all, headSize + fmt48.Length);
        block.CopyTo(all, dataOff);

        string path = Path.Combine(Path.GetTempPath(), $"awc_sidecar_{Guid.NewGuid():N}.awc");
        File.WriteAllBytes(path, all);
        string sidecar = path + ".awc.json";
        try
        {
            var awc = new AwcFile(path);
            var st = awc.Streams[0];
            var tags = AwcExportMetadata.BuildTags("T", "A", null, null, st, awc.Markers);
            RageExportMetadata.WriteSidecar(sidecar, awc, null, 0, tags, "out.opus");

            using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
            var root = doc.RootElement;
            Assert.Equal("out.opus", root.GetProperty("file").GetString());
            Assert.Equal("music", root.GetProperty("container").GetProperty("kind").GetString());
            Assert.Equal(0x0025u, root.GetProperty("container").GetProperty("flags").GetUInt32());
            Assert.Equal("010CD333", root.GetProperty("stream").GetProperty("id").GetString());
            Assert.Equal(2, root.GetProperty("stream").GetProperty("channels").GetInt32());
            Assert.True(root.GetProperty("markers").GetArrayLength() >= 1);
            Assert.Equal("beat", root.GetProperty("markers")[0].GetProperty("name").GetString());
            Assert.True(root.GetProperty("chunks").GetArrayLength() >= 3);
            Assert.True(root.GetProperty("tags").TryGetProperty("AWC_STREAM_ID", out _));
        }
        finally
        {
            File.Delete(path);
            File.Delete(sidecar);
        }
    }

    [Fact]
    public void BuildId3Chunk_PreservesGainHeadroomAndCustomTags()
    {
        var st = StreamWith(headroom: 348);
        var tags = AwcExportMetadata.BuildTags("Track", "Artist", "Station", 2, st, headroomApplied: true);

        byte[]? chunk = AwcExportMetadata.BuildId3Chunk(tags);
        Assert.NotNull(chunk);
        Assert.Equal(0, chunk!.Length % 2); // RIFF even-byte padded
        Assert.Equal("id3 "u8, chunk.AsSpan(0, 4).ToArray());
        Assert.Equal("ID3"u8, chunk.AsSpan(8, 3).ToArray());
        Assert.Equal(3, chunk[11]); // ID3v2.3

        // Parse the ID3v2.3 frames out of the RIFF id3  chunk to verify exact binary framing.
        var textFrames = new Dictionary<string, string>(StringComparer.Ordinal);
        var txxxFrames = new Dictionary<string, string>(StringComparer.Ordinal);
        int pos = 18; // 8-byte RIFF header + 10-byte ID3 header
        int id3End = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4));
        while (pos + 10 <= id3End)
        {
            string id = Encoding.ASCII.GetString(chunk, pos, 4);
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk.AsSpan(pos + 4));
            pos += 10;
            var payload = chunk.AsSpan(pos, size);
            pos += size;
            Assert.Equal(0x01, payload[0]); // UTF-16 with BOM
            if (id == "TXXX")
            {
                // BOM(2) + desc + NUL(2) + BOM(2) + val
                int split = -1;
                for (int i = 3; i + 1 < payload.Length; i += 2)
                {
                    if (payload[i] == 0 && payload[i + 1] == 0)
                    {
                        split = i;
                        break;
                    }
                }
                Assert.True(split > 3);
                string desc = Encoding.Unicode.GetString(payload.Slice(3, split - 3));
                string val = Encoding.Unicode.GetString(payload.Slice(split + 4));
                txxxFrames[desc] = val;
            }
            else
            {
                textFrames[id] = Encoding.Unicode.GetString(payload.Slice(3));
            }
        }

        Assert.Equal("Track", textFrames["TIT2"]);
        Assert.Equal("Artist", textFrames["TPE1"]);
        Assert.Equal("Station", textFrames["TALB"]);
        Assert.Equal("2", textFrames["TRCK"]);
        Assert.Equal("-3.48 dB", txxxFrames["REPLAYGAIN_TRACK_GAIN"]);
        Assert.Equal("348", txxxFrames["AWC_HEADROOM"]);
        Assert.Equal("+3.48 dB", txxxFrames["AWC_HEADROOM_DB"]);
        Assert.Equal("-3.48 dB", txxxFrames["AWC_GAIN_DB"]);
        Assert.Equal(OggOpusWriter.HeadroomToOpusGain(348).ToString(), txxxFrames["AWC_OPUS_GAIN_Q78"]);
        Assert.Equal("true", txxxFrames["AWC_HEADROOM_APPLIED"]);
    }

    [Fact]
    public void NormalizeForFfmpeg_PreservesReplayGainAndAwcTags()
    {
        var st = StreamWith(headroom: 250);
        var markers = new List<AwcMarker>
        {
            new(AwcMarker.BeatHash, "beat", 0f, 0),
            new(AwcMarker.BeatHash, "beat", 0f, 24000),
        };
        var tags = AwcExportMetadata.BuildTags("Title", "Artist", "Album", 5, st, markers, headroomApplied: true);

        var mp3Meta = AwcExportMetadata.NormalizeForFfmpeg(tags, ExportFormat.Mp3);
        Assert.Equal("Title", mp3Meta["title"]);
        Assert.Equal("5", mp3Meta["track"]);
        Assert.Equal("120", mp3Meta["TBPM"]);
        Assert.Equal("-2.50 dB", mp3Meta["REPLAYGAIN_TRACK_GAIN"]);
        Assert.Equal("250", mp3Meta["AWC_HEADROOM"]);
        Assert.Equal("+2.50 dB", mp3Meta["AWC_HEADROOM_DB"]);
        Assert.Equal("-2.50 dB", mp3Meta["AWC_GAIN_DB"]);
        Assert.Equal("true", mp3Meta["AWC_HEADROOM_APPLIED"]);

        var flacMeta = AwcExportMetadata.NormalizeForFfmpeg(tags, ExportFormat.Flac);
        Assert.Equal("120", flacMeta["BPM"]);
        Assert.Equal("5", flacMeta["track"]);
        Assert.Equal("-2.50 dB", flacMeta["REPLAYGAIN_TRACK_GAIN"]);

        var opusMeta = AwcExportMetadata.NormalizeForFfmpeg(tags, ExportFormat.Opus);
        Assert.False(opusMeta.ContainsKey("REPLAYGAIN_TRACK_GAIN"));
        Assert.False(opusMeta.ContainsKey("REPLAYGAIN_TRACK_PEAK"));
        Assert.Equal("250", opusMeta["AWC_HEADROOM"]);
    }

    [Fact]
    public void BuildOpusTags_StripsReplayGainAndSetsR128PerRfc7845()
    {
        var st = StreamWith(headroom: 348);
        var baseTags = AwcExportMetadata.BuildTags("Song", "Artist", "Station", 1, st, headroomApplied: true);
        Assert.True(baseTags.ContainsKey("REPLAYGAIN_TRACK_GAIN"));

        // Passthrough Opus: headroom is in OpusHead.output_gain -> R128_TRACK_GAIN=0, no REPLAYGAIN_*
        var inHeader = AwcExportMetadata.BuildOpusTags(baseTags, st.Headroom, headroomInHeader: true);
        Assert.False(inHeader.ContainsKey("REPLAYGAIN_TRACK_GAIN"));
        Assert.False(inHeader.ContainsKey("REPLAYGAIN_TRACK_PEAK"));
        Assert.Equal("0", inHeader["R128_TRACK_GAIN"]);
        Assert.Equal("348", inHeader["AWC_HEADROOM"]);
        Assert.Equal("-3.48 dB", inHeader["AWC_GAIN_DB"]);

        // Re-encoded Opus (header gain 0): R128_TRACK_GAIN carries the Q7.8 headroom gain, no REPLAYGAIN_*
        var inTag = AwcExportMetadata.BuildOpusTags(baseTags, st.Headroom, headroomInHeader: false);
        Assert.False(inTag.ContainsKey("REPLAYGAIN_TRACK_GAIN"));
        Assert.Equal(OggOpusWriter.HeadroomToOpusGain(348).ToString(), inTag["R128_TRACK_GAIN"]);
    }

    [Fact]
    public void ApplyExportReplayGain_PreventsDoubleGainWhenHeadroomBaked()
    {
        var st = StreamWith(headroom: 348);

        var baked = new Dictionary<string, string>();
        AwcExportMetadata.ApplyExportReplayGain(baked, st, headroomBakedIntoSamples: true);
        Assert.Equal("+0.00 dB", baked["REPLAYGAIN_TRACK_GAIN"]);
        Assert.Equal("0.891", baked["REPLAYGAIN_TRACK_PEAK"]);

        var raw = new Dictionary<string, string>();
        AwcExportMetadata.ApplyExportReplayGain(raw, st, headroomBakedIntoSamples: false);
        Assert.Equal("-3.48 dB", raw["REPLAYGAIN_TRACK_GAIN"]);
        Assert.Equal("0.891", raw["REPLAYGAIN_TRACK_PEAK"]);
    }

    [Fact]
    public void BuildWavInfoChunk_NormalizesEmDashWithoutUtf8Mojibake()
    {
        var info = AwcExportMetadata.BuildWavInfoChunk(new Dictionary<string, string>
        {
            ["title"] = "Example Mission \u2014 Branch 1 \u2014 Main / Stealth Path",
        });
        Assert.NotNull(info);
        string latin1 = Encoding.Latin1.GetString(info!);
        Assert.Contains("Example Mission - Branch 1 - Main / Stealth Path", latin1);
        Assert.DoesNotContain("â€", latin1);
    }
}
