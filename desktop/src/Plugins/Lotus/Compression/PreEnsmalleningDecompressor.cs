using System.Buffers.Binary;

namespace Awc.Plugin.Lotus.Compression;

/// <summary>
/// Port of <c>lotus-lib/src/compression/pre_ensmallening.rs</c> (custom LZ dictionary copy).
/// </summary>
public static class PreEnsmalleningDecompressor
{
    public static byte[] Decompress(ReadOnlySpan<byte> compressedData, int decompressedLength)
    {
        var output = new List<byte>(decompressedLength);
        int pos = 0;

        while (pos < compressedData.Length)
        {
            if (pos + 4 > compressedData.Length)
            {
                throw new InvalidDataException("Block header incomplete.");
            }

            int blockCompLen = BinaryPrimitives.ReadUInt16BigEndian(compressedData.Slice(pos, 2));
            int blockDecompLen = BinaryPrimitives.ReadUInt16BigEndian(compressedData.Slice(pos + 2, 2));
            pos += 4;

            if (pos + blockCompLen > compressedData.Length)
            {
                throw new InvalidDataException("Block data incomplete.");
            }

            ReadOnlySpan<byte> payload = compressedData.Slice(pos, blockCompLen);
            pos += blockCompLen;

            if (blockCompLen == blockDecompLen)
            {
                output.AddRange(payload);
            }
            else
            {
                var blockOut = new byte[blockDecompLen];
                DecompressCustomLz(payload, blockOut);
                output.AddRange(blockOut);
            }
        }

        return [.. output];
    }

    public static void DecompressCustomLz(ReadOnlySpan<byte> compressed, Span<byte> output)
    {
        int compPos = 0;
        int decompPos = 0;

        while (compPos < compressed.Length)
        {
            int codeWord = compressed[compPos++];

            if (codeWord < 32)
            {
                int copyLen = codeWord + 1;
                if (decompPos + copyLen > output.Length)
                {
                    throw new InvalidDataException("Decompression buffer overflow in literal copy.");
                }
                if (compPos + copyLen > compressed.Length)
                {
                    throw new InvalidDataException("Compression buffer read overrun in literal copy.");
                }

                compressed.Slice(compPos, copyLen).CopyTo(output.Slice(decompPos, copyLen));
                decompPos += copyLen;
                compPos += copyLen;
                continue;
            }

            int matchLen = codeWord >> 5;
            if (matchLen == 7)
            {
                if (compPos >= compressed.Length)
                {
                    throw new InvalidDataException("Compression buffer read overrun in copy length extension.");
                }
                matchLen += compressed[compPos++];
            }

            if (compPos >= compressed.Length)
            {
                throw new InvalidDataException("Compression buffer read overrun in dictionary distance.");
            }

            int dictDist = ((codeWord & 0x1F) << 8) | compressed[compPos++];
            matchLen += 2;

            if (decompPos + matchLen > output.Length)
            {
                throw new InvalidDataException("Decompression buffer overflow in dictionary copy.");
            }

            int start = decompPos - 1 - dictDist;
            if (start < 0)
            {
                throw new InvalidDataException("Negative lookbehind offset in custom LZ stream.");
            }

            if (start + matchLen <= decompPos)
            {
                output.Slice(start, matchLen).CopyTo(output.Slice(decompPos, matchLen));
            }
            else
            {
                for (int i = 0; i < matchLen; i++)
                {
                    output[decompPos + i] = output[start + i];
                }
            }

            decompPos += matchLen;
        }
    }
}
