using System.Text;

namespace Awc.Plugin.Rage.Hashing;

/// <summary>
/// Jenkins One-At-A-Time (JOAAT) 32-bit hash as used by RAGE audio configs, stream IDs, and text tables.
/// </summary>
public static class Joaat
{
    public const uint StreamIdMask = 0x1FFFFFFF;

    public static uint Update(uint hash, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            hash += b;
            hash += hash << 10;
            hash ^= hash >> 6;
        }
        return hash;
    }

    public static uint Finish(uint hash)
    {
        hash += hash << 3;
        hash ^= hash >> 11;
        hash += hash << 15;
        return hash;
    }

    public static uint Hash(string text)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(text.ToLowerInvariant());
        return Finish(Update(0, bytes));
    }

    public static uint HashBytes(ReadOnlySpan<byte> data) => Finish(Update(0, data));
}
