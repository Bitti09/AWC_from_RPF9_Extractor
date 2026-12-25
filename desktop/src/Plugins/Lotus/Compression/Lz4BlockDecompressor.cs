using System.Buffers.Binary;
using K4os.Compression.LZ4;

namespace Awc.Plugin.Lotus.Compression;

/// <summary>
/// Port of <c>lotus-lib/src/compression/lz.rs</c>: size-prepended LZ4 block decompression
/// backed by <c>K4os.Compression.LZ4</c> (4-byte LE uncompressed length + raw LZ4 block).
/// </summary>
public static class Lz4BlockDecompressor
{
    public static int DecompressSizePrepended(ReadOnlySpan<byte> compressed, Span<byte> destination)
    {
        if (compressed.Length < 4)
        {
            throw new InvalidDataException("LZ4 size-prepended payload is shorter than 4 bytes.");
        }

        int expectedSize = BinaryPrimitives.ReadInt32LittleEndian(compressed[..4]);
        if (expectedSize < 0 || expectedSize > destination.Length)
        {
            throw new InvalidDataException($"LZ4 expected size {expectedSize} exceeds output buffer ({destination.Length}).");
        }

        int decoded = LZ4Codec.Decode(compressed[4..], destination[..expectedSize]);
        if (decoded < 0)
        {
            throw new InvalidDataException("LZ4 block decompression failed.");
        }

        return decoded;
    }
}
