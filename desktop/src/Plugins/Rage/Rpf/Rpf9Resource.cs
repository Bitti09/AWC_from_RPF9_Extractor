using System.IO.Compression;

namespace Awc.Plugin.Rage.Rpf;

/// <summary>
/// Joins the paged resource payload of an RPF9 member back into its system and
/// graphics sections. A resource starts with a 16-byte clear header, followed by
/// zlib pages (normally aligned to 16 bytes) and possibly an uncompressed tail.
/// </summary>
public static class Rpf9Resource
{
    public const int HeaderSize = 16;
    private const int RawPageSize = 0x10000;

    public static byte[]? Unpack(byte[] stored, long systemSize, long graphicsSize)
    {
        long total = systemSize + graphicsSize;
        if (stored.Length == 0 || total <= 0 || total > int.MaxValue)
            return null;

        int start;
        if (stored.Length > 18 && !IsZlibHeader(stored, 0) && IsZlibHeader(stored, 16))
            start = 16;
        else if (IsZlibHeader(stored, 0))
            start = 0;
        else
        {
            if (stored.Length >= HeaderSize + total && AllZero(stored.AsSpan(0, HeaderSize)))
                return stored.AsSpan(HeaderSize, (int)total).ToArray();
            if (stored.Length >= total)
                return stored.AsSpan(0, (int)total).ToArray();
            return UnpackRawPages(stored, total, 16) ?? UnpackRawPages(stored, total, 0);
        }

        var body = new byte[total];
        int written = 0;
        int page = start;
        while (written < total)
        {
            if (!IsZlibHeader(stored, page))
            {
                // A full raw page may sit between compressed pages when compressing
                // it would not save space. A short remainder is the plain tail.
                if (written > 0 && total - written > RawPageSize && page + RawPageSize <= stored.Length)
                {
                    Array.Copy(stored, page, body, written, RawPageSize);
                    written += RawPageSize;
                    page += RawPageSize;
                    continue;
                }
                break;
            }

            var inflated = InflatePage(stored, page, total - written);
            if (inflated is null)
                break;
            var (content, consumed) = inflated.Value;
            if (content.Length == 0 || content.Length > total - written)
            {
                // Keep what fits; the exact-size check below reports a mismatch.
                int take = (int)Math.Min(content.Length, total - written);
                Array.Copy(content, 0, body, written, take);
                written += take;
                break;
            }
            Array.Copy(content, 0, body, written, content.Length);
            written += content.Length;
            if (written >= total)
                break;

            int end = page + consumed;
            int aligned = (end + 15) & ~15;
            bool nextAtEnd = IsZlibHeader(stored, end);
            bool nextAligned = IsZlibHeader(stored, aligned);

            // Some terrain resources store a 16-byte record between two pages.
            bool prefixedNext = !nextAtEnd && !nextAligned &&
                                aligned + 18 <= stored.Length && IsZlibHeader(stored, aligned + 16) &&
                                total - written >= 16;
            if (prefixedNext)
            {
                Array.Copy(stored, aligned, body, written, 16);
                written += 16;
                page = aligned + 16;
            }
            else
            {
                page = nextAligned || !nextAtEnd ? aligned : end;
            }
        }

        long tail = total - written;
        if (tail > 0 && page >= 0 && page + tail <= stored.Length)
        {
            Array.Copy(stored, page, body, written, (int)tail);
            written += (int)tail;
        }
        return written == total ? body : null;
    }

    private static byte[]? UnpackRawPages(byte[] stored, long total, int start)
    {
        if (start >= stored.Length || total > int.MaxValue)
            return null;
        var body = new byte[total];
        int written = 0;
        int page = start;
        while (written < total && page < stored.Length)
        {
            try
            {
                using var input = new MemoryStream(stored, page, stored.Length - page, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
                int pageStart = written;
                int remaining = (int)(total - written);
                while (remaining > 0)
                {
                    int read = deflate.Read(body, written, remaining);
                    if (read == 0)
                        break;
                    written += read;
                    remaining -= read;
                }
                if (written == pageStart)
                    break;
                page = (page + (int)input.Position + 15) & ~15;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return null;
            }
        }
        return written == total ? body : null;
    }

    private static (byte[] Content, int Consumed)? InflatePage(byte[] data, int start, long limit)
    {
        try
        {
            using var input = new MemoryStream(data, start, data.Length - start, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
            using var output = new MemoryStream();
            var buffer = new byte[32768];
            uint adler = 1;
            long total = 0;
            while (true)
            {
                int n = zlib.Read(buffer, 0, buffer.Length);
                if (n == 0)
                    break;
                total += n;
                if (total > limit + 65536)
                    return null;
                adler = ZlibHelper.ComputeAdler32(buffer.AsSpan(0, n), adler);
                output.Write(buffer, 0, n);
            }
            if (total == 0)
                return null;
            int reported = start + (int)input.Position;
            int exactEnd = ZlibHelper.FindAdlerTrailer(data, start, reported, adler);
            return (output.ToArray(), exactEnd - start);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static bool IsZlibHeader(byte[] data, int at)
    {
        if (at < 0 || at + 2 > data.Length)
            return false;
        byte cmf = data[at];
        byte flg = data[at + 1];
        return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 &&
               ((cmf << 8) | flg) % 31 == 0 && (flg & 0x20) == 0;
    }

    private static bool AllZero(ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            if (b != 0)
                return false;
        return true;
    }
}
