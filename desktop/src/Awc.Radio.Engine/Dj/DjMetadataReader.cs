using System.Buffers.Binary;
using Awc.Core.Containers;
using Awc.Core.GameData;
using Awc.Core.Hashing;

namespace Awc.Radio.Engine.Dj;

/// <summary>
/// Port of <c>radio/awc_dj.py</c>: extracts <c>0xBD</c> marker events directly from AWC containers inside
/// <c>audio.rpf</c> — specifically <c>joaat("dj")</c> talk windows and <c>joaat("intro")</c> cue-in points.
/// </summary>
public static class DjMetadataReader
{
    public const byte MarkersChunkTag = 0xBD;
    public const double SlackSeconds = 0.6;
    public const double CueMaxSeconds = 3.0;
    public const double BedQuietFloorDb = -40.0;

    public static readonly uint DjEventHash = Joaat.Hash("dj");
    public static readonly uint IntroEventHash = Joaat.Hash("intro");

    public static List<(uint EventHash, double Seconds)> ReadMarkerEvents(Stream archiveStream, long baseOffset)
    {
        var result = new List<(uint, double)>();
        archiveStream.Seek(baseOffset, SeekOrigin.Begin);
        Span<byte> hdr = stackalloc byte[16];
        if (ReadExact(archiveStream, hdr) < 16 || !hdr[..4].SequenceEqual("ADAT"u8))
        {
            return result;
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..8]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
        uint infoEnd = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);
        if (infoEnd < 16 || infoEnd > 0x10000)
        {
            return result;
        }

        var head = new byte[infoEnd];
        hdr.CopyTo(head);
        if (ReadExact(archiveStream, head.AsSpan(16)) < infoEnd - 16)
        {
            return result;
        }

        foreach (var (start, end, step) in GetChunkPlaces(flags, count, (int)infoEnd))
        {
            for (int i = start; i < end; i += step)
            {
                if (i < 0 || i + 8 > head.Length) continue;
                ulong v = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(i, 8));
                byte tag = (byte)(v >> 56);
                int off = (int)(v & 0x0FFFFFFF);
                int size = (int)((v >> 28) & 0x0FFFFFFF);
                if (tag == MarkersChunkTag && size >= 16 && size <= 0x100000)
                {
                    var data = new byte[size];
                    archiveStream.Seek(baseOffset + off, SeekOrigin.Begin);
                    int got = ReadExact(archiveStream, data);
                    for (int k = 0; k <= got - 16; k += 16)
                    {
                        uint nameHash = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(k, 4));
                        uint sampleTs = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(k + 8, 4));
                        result.Add((nameHash, sampleTs / 48000.0));
                    }
                    return result;
                }
            }
        }

        return result;
    }

    public static List<(double Start, double End)> ReadDjWindows(Stream archiveStream, long baseOffset)
    {
        var times = ReadMarkerEvents(archiveStream, baseOffset)
            .Where(e => e.EventHash == DjEventHash)
            .Select(e => e.Seconds)
            .OrderBy(t => t)
            .ToList();

        var windows = new List<(double, double)>();
        for (int i = 0; i + 1 < times.Count; i += 2)
        {
            double a = Math.Round(times[i], 2);
            double b = Math.Round(times[i + 1], 2);
            if (b > a)
            {
                windows.Add((a, b));
            }
        }
        return windows;
    }

    public static double ReadCueInSeconds(Stream archiveStream, long baseOffset)
    {
        var intros = ReadMarkerEvents(archiveStream, baseOffset)
            .Where(e => e.EventHash == IntroEventHash)
            .Select(e => e.Seconds)
            .ToList();

        if (intros.Count == 0)
        {
            return 0.0;
        }

        double at = intros.Min();
        return at is >= 0.05 and <= CueMaxSeconds ? Math.Round(at, 2) : 0.0;
    }

    public static void PopulateCuesAndWindows(string rpfPath, IEnumerable<RadioStationDefinition> stations)
    {
        if (!File.Exists(rpfPath))
        {
            return;
        }

        using var fs = new FileStream(rpfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        foreach (var st in stations)
        {
            foreach (var song in st.Songs)
            {
                song.CueInSeconds = ReadCueInSeconds(fs, song.BaseOffset);
                song.DjWindows = ReadDjWindows(fs, song.BaseOffset);
            }
        }
    }

    private static IEnumerable<(int Start, int End, int Step)> GetChunkPlaces(ushort flags, uint count, int infoOff)
    {
        yield return (0x10, infoOff - 7, 4);
        if ((flags & 0xFF) == AwcFile.MusicFlags && (count & 1) == 1)
        {
            yield return (20 + 10 * (int)count, infoOff - 7, 8);
        }
    }

    private static int ReadExact(Stream s, Span<byte> buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf[total..]);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
