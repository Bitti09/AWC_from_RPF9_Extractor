using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace Awc.Plugin.Lotus.Compression;

/// <summary>
/// Port of <c>lotus-lib/src/compression/post_ensmallening.rs</c>. Reads 8-byte big-endian
/// block headers and dispatches Oodle (magic <c>0x8C</c>), uncompressed copy, or LZ4.
/// </summary>
public static class PostEnsmalleningDecompressor
{
    public const int MaxBlockCompressedSize = 0x40000;

    public static bool IsPostEnsmalleningHeader(ReadOnlySpan<byte> header8) =>
        header8.Length >= 8 && header8[0] == 0x80 && (header8[7] & 0x0F) == 0x01;

    public static bool TryParseBlockLengths(ReadOnlySpan<byte> header8, out int compressedLen, out int decompressedLen)
    {
        if (!IsPostEnsmalleningHeader(header8))
        {
            compressedLen = 0;
            decompressedLen = 0;
            return false;
        }

        uint num1 = BinaryPrimitives.ReadUInt32BigEndian(header8[0..4]);
        uint num2 = BinaryPrimitives.ReadUInt32BigEndian(header8[4..8]);
        compressedLen = (int)((num1 >> 2) & 0xFFFFFF);
        decompressedLen = (int)((num2 >> 5) & 0xFFFFFF);
        return true;
    }

    public static byte[] Decompress(
        SafeFileHandle handle,
        long fileLength,
        long startOffset,
        int compressedLen,
        int decompressedLen)
    {
        var output = new byte[decompressedLen];
        byte[] compBuffer = [];
        int decompPos = 0;
        long cursor = startOffset;
        Span<byte> header = stackalloc byte[8];

        while (decompPos < decompressedLen)
        {
            int blockCompLen;
            int blockDecompLen;

            int headerRead = RandomAccess.Read(handle, header, cursor);
            if (headerRead == 8 && TryParseBlockLengths(header, out int parsedComp, out int parsedDecomp))
            {
                cursor += 8;
                blockCompLen = parsedComp;
                blockDecompLen = parsedDecomp;
            }
            else
            {
                blockCompLen = compressedLen;
                blockDecompLen = decompressedLen;
            }

            if (decompPos + blockDecompLen > decompressedLen)
            {
                throw new InvalidDataException(
                    $"Decompressed past file length: pos={decompPos}, block={blockDecompLen}, total={decompressedLen}.");
            }

            long remaining = fileLength - cursor;
            if (blockCompLen < 0 || blockCompLen > Math.Min(remaining, MaxBlockCompressedSize))
            {
                throw new InvalidDataException(
                    $"Block compressed length {blockCompLen} exceeds limits (remaining={remaining}).");
            }

            if (compBuffer.Length < blockCompLen)
            {
                compBuffer = new byte[blockCompLen];
            }

            int read = RandomAccess.Read(handle, compBuffer.AsSpan(0, blockCompLen), cursor);
            if (read != blockCompLen)
            {
                throw new EndOfStreamException($"Expected {blockCompLen} compressed bytes, read {read}.");
            }
            cursor += blockCompLen;

            if (blockCompLen > 0 && compBuffer[0] == 0x8C)
            {
                OodleNative.Decompress(compBuffer.AsSpan(0, blockCompLen), output.AsSpan(decompPos, blockDecompLen));
            }
            else if (blockCompLen == blockDecompLen)
            {
                compBuffer.AsSpan(0, blockCompLen).CopyTo(output.AsSpan(decompPos, blockDecompLen));
            }
            else
            {
                Lz4BlockDecompressor.DecompressSizePrepended(
                    compBuffer.AsSpan(0, blockCompLen),
                    output.AsSpan(decompPos, blockDecompLen));
            }

            decompPos += blockDecompLen;
        }

        return output;
    }
}
