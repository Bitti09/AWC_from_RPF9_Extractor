using System.Text.Json;
using System.Text.Json.Serialization;
using Awc.Audio;
using Awc.Plugin.Rage.Containers;

namespace Awc.Plugin.Rage.Audio;

/// <summary>RAGE-only traceability sidecar (<c>*.awc.json</c>) with every parsed container field.</summary>
public static class RageExportMetadata
{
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
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        }));
    }
}
