using System.Buffers.Binary;
using System.IO.Compression;

namespace Awc.Plugin.Rage.Rpf;

/// <summary>
/// Exact zlib stream inflater that determines the true compressed byte length (matching Python's
/// <c>zlib.decompressobj().unused_data</c>) by locating the big-endian Adler-32 trailer within the
/// buffered tail read by .NET's <see cref="ZLibStream"/>.
/// </summary>
public static class ZlibHelper
{
    private const uint AdlerMod = 65521;

    public static uint ComputeAdler32(ReadOnlySpan<byte> data, uint seed = 1)
    {
        uint s1 = seed & 0xFFFF;
        uint s2 = (seed >> 16) & 0xFFFF;
        for (int i = 0; i < data.Length; i++)
        {
            s1 = (s1 + data[i]) % AdlerMod;
            s2 = (s2 + s1) % AdlerMod;
        }
        return (s2 << 16) | s1;
    }

    /// <summary>
    /// Inflates a single zlib stream starting at <paramref name="start"/> in <paramref name="data"/>.
    /// Returns the uncompressed bytes and the exact byte offset immediately after the 4-byte Adler-32 trailer,
    /// or <c>null</c> if <paramref name="start"/> is not a valid zlib stream.
    /// </summary>
    public static (byte[] Content, int ExactEnd)? TryInflateExact(byte[] data, int start, int maxSlice = 2 << 20, int maxUnpacked = 64 << 20)
    {
        if (start < 0 || start + 6 > data.Length) return null;
        if (data[start] != 0x78 || data[start + 1] is not (0x01 or 0x5E or 0x9C or 0xDA)) return null;

        int sliceLen = Math.Min(data.Length - start, maxSlice);
        try
        {
            using var ms = new MemoryStream(data, start, sliceLen, writable: false);
            using var z = new ZLibStream(ms, CompressionMode.Decompress, leaveOpen: true);
            using var outMs = new MemoryStream(4096);
            var buf = new byte[16384];
            uint adler = 1;
            int total = 0;
            while (true)
            {
                int n = z.Read(buf, 0, buf.Length);
                if (n == 0) break;
                total += n;
                if (total > maxUnpacked) return null;
                adler = ComputeAdler32(buf.AsSpan(0, n), adler);
                outMs.Write(buf, 0, n);
            }

            if (total == 0) return null;

            int reportedEnd = start + (int)ms.Position;
            int exactEnd = FindAdlerTrailer(data, start, reportedEnd, adler);
            return (outMs.ToArray(), exactEnd);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Finds the exact end offset (immediately after the 4-byte big-endian Adler-32 footer)
    /// within the tail window buffered by <see cref="ZLibStream"/>.
    /// </summary>
    public static int FindAdlerTrailer(ReadOnlySpan<byte> data, int streamStart, int reportedEnd, uint adler32)
    {
        int hi = Math.Min(reportedEnd, data.Length);
        int lo = Math.Max(streamStart + 6, hi - 32768);
        Span<byte> trailer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(trailer, adler32);

        for (int end = hi; end >= lo; end--)
        {
            if (data[end - 4] == trailer[0] &&
                data[end - 3] == trailer[1] &&
                data[end - 2] == trailer[2] &&
                data[end - 1] == trailer[3])
            {
                return end;
            }
        }

        return reportedEnd;
    }
}
