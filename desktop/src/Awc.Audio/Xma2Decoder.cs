using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Awc.Core.Storage;

namespace Awc.Audio;

/// <summary>
/// Decodes AWC XMA2 streams (codec 5) through FFmpeg. The raw <c>0x55</c> payload is wrapped in a
/// RIFF/WAVE container whose <c>fmt </c> chunk carries the XMA2 wave format (tag 0x0166), which
/// FFmpeg detects as xwma and hands to its XMA2 decoder. The decoded 32-bit float samples are
/// cached on disk so FFmpeg runs only once per stream. When FFmpeg is missing, callers report the
/// <see cref="AwcCodecSupport.NeedsFfmpeg"/> state instead of failing.
/// </summary>
public static class Xma2Decoder
{
    public const ushort Xma2FormatTag = 0x0166;
    public const int XmaBlockAlign = 2048;

    /// <summary>
    /// Builds the RIFF XMA2 wrapper: <c>fmt </c> = WAVEFORMATEX (18 bytes) + XMA2WAVEFORMAT
    /// extension (34 bytes), followed by the raw <c>data</c> chunk.
    /// </summary>
    public static byte[] BuildRiffXma2(ReadOnlySpan<byte> xmaData, int channels, int sampleRate, uint sampleCount)
    {
        long seconds = Math.Max(1, sampleCount / Math.Max(1u, (uint)Math.Max(1, sampleRate)));
        uint avgBytesPerSec = (uint)Math.Clamp(xmaData.Length / seconds, 1, int.MaxValue);
        uint channelMask = channels >= 2 ? 0x3u : 0x4u; // stereo front L/R / mono center

        const int fmtSize = 18 + 34; // WAVEFORMATEX + XMA2WAVEFORMAT
        int dataSize = xmaData.Length;
        uint riffSize = (uint)(4 + (8 + fmtSize) + (8 + dataSize) + (dataSize & 1));

        var riff = new byte[8 + riffSize];
        "RIFF"u8.CopyTo(riff);
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(4), (uint)riffSize);
        "WAVE"u8.CopyTo(riff.AsSpan(8));

        var fmt = riff.AsSpan(12);
        "fmt "u8.CopyTo(fmt);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt[4..], (uint)fmtSize);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[8..], Xma2FormatTag);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[10..], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt[12..], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt[16..], avgBytesPerSec);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[20..], XmaBlockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[22..], 0); // wBitsPerSample: 0 for XMA2
        BinaryPrimitives.WriteUInt16LittleEndian(fmt[24..], 34); // cbSize

        var ext = fmt[26..];
        // XMA2WAVEFORMAT (34 bytes, the "XMA2WAVEFORMATEX" FFmpeg's decoder expects):
        // wNumStreams is a u16 and dwChannelMask sits at +2 — FFmpeg reads the mask from
        // extradata+2, so the struct must not be shifted (verified against ffmpeg 9, plan 7b).
        BinaryPrimitives.WriteUInt16LittleEndian(ext[0..], 1);            // wNumStreams
        BinaryPrimitives.WriteUInt32LittleEndian(ext[2..], channelMask);  // dwChannelMask
        BinaryPrimitives.WriteUInt32LittleEndian(ext[6..], sampleCount);  // dwSamplesEncoded
        BinaryPrimitives.WriteUInt32LittleEndian(ext[10..], XmaBlockAlign); // dwBytesPerBlock
        BinaryPrimitives.WriteUInt32LittleEndian(ext[14..], 0);           // dwBlockAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(ext[18..], 0);           // dwLoopBegin
        BinaryPrimitives.WriteUInt32LittleEndian(ext[22..], 0);           // dwLoopLength
        ext[26] = 0;                                                      // bLoopCount
        ext[27] = 0;                                                      // bEncoderVersion
        // 6 zero bytes pad the extension to its documented 34-byte size.

        var data = riff.AsSpan(12 + 8 + fmtSize);
        "data"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data[4..], (uint)dataSize);
        xmaData.CopyTo(data[8..]);

        return riff;
    }

    /// <summary>
    /// Decodes the XMA2 payload once and caches the result as raw 32-bit float LE at the decoded
    /// rate and channel count. Returns the cache file path, or null when FFmpeg is missing.
    /// Throws when FFmpeg is present but the stream does not decode.
    /// </summary>
    public static string? DecodeToCachedFloat(
        string archivePath,
        long offset,
        long size,
        int channels,
        int sampleRate,
        uint sampleCount,
        byte[] rawData,
        AppPaths? paths = null)
    {
        string? ffmpeg = FfmpegLocator.FindFfmpeg();
        if (ffmpeg is null)
        {
            return null;
        }

        paths ??= AppPaths.Default;
        string cacheKey = Sha1($"{Path.GetFullPath(archivePath).ToLowerInvariant()}|{offset}|{size}|{channels}|{sampleRate}|{sampleCount}");
        string cacheDir = Path.Combine(paths.CacheDir, "xma2");
        Directory.CreateDirectory(cacheDir);
        string cached = Path.Combine(cacheDir, cacheKey + ".f32");
        if (File.Exists(cached) && new FileInfo(cached).Length > 0)
        {
            return cached;
        }

        string wrapper = Path.Combine(cacheDir, cacheKey + ".xwma");
        string decoded = cached + ".tmp";
        try
        {
            File.WriteAllBytes(wrapper, BuildRiffXma2(rawData, channels, sampleRate, sampleCount));
            // FFmpeg's xma2 decoder refuses to open without an explicit channel layout
            // ("Decoder requires channel layout to be set"); FFmpeg 7 renamed the input
            // option to -ch_layout, older releases want -channel_layout. Try both.
            string layout = channels >= 2 ? "stereo" : "mono";
            string[] baseArgs =
            [
                "-y", "-v", "error", "-map", "0:a:0", "-f", "f32le", "-c:a", "pcm_f32le",
                decoded,
            ];
            Exception? lastError = null;
            foreach (string layoutOption in (string[])["-ch_layout", "-channel_layout"])
            {
                try
                {
                    FfmpegLocator.RunFfmpegAsync(ffmpeg,
                    [
                        layoutOption, layout, "-i", wrapper,
                        .. baseArgs,
                    ]).GetAwaiter().GetResult();

                    lastError = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try { if (File.Exists(decoded)) File.Delete(decoded); } catch { /* retry */ }
                }
            }

            if (lastError is not null)
            {
                throw new InvalidOperationException($"FFmpeg failed to decode the XMA2 stream: {lastError.Message}", lastError);
            }

            if (new FileInfo(decoded).Length == 0)
            {
                throw new InvalidOperationException("FFmpeg decoded the XMA2 stream to no samples.");
            }

            File.Move(decoded, cached, overwrite: true);
            return cached;
        }
        finally
        {
            try { if (File.Exists(wrapper)) File.Delete(wrapper); } catch { /* best effort */ }
            try { if (File.Exists(decoded)) File.Delete(decoded); } catch { /* best effort */ }
        }
    }

    private static string Sha1(string text) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
