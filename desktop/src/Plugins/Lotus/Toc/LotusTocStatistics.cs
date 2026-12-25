namespace Awc.Plugin.Lotus.Toc;

/// <summary>File size distribution buckets matching <c>lotus-lib/src/toc/statistics.rs</c>.</summary>
public readonly record struct LotusSizeDistribution(
    int Under1Kb,
    int KbToMb,
    int MbTo10Mb,
    int Over10Mb);

/// <summary>Summary statistics for one loaded <see cref="LotusToc"/>.</summary>
public sealed record LotusTocStatistics(
    int DirectoryCount,
    int FileCount,
    long TotalCompressedSize,
    long TotalDecompressedSize,
    double CompressionRatio,
    int UncompressedCount,
    LotusSizeDistribution SizeDistribution);

public static class LotusTocStatisticsExtensions
{
    public static int TotalEntries(this LotusToc toc) =>
        toc.Directories.Count + toc.Files.Count;

    public static LotusTocNode? GetLargestFile(this LotusToc toc) =>
        toc.Files.MaxBy(n => n.Length);

    public static LotusTocStatistics GetStatistics(this LotusToc toc)
    {
        long totalComp = 0;
        long totalDecomp = 0;
        int uncompressed = 0;
        int under1Kb = 0, kbToMb = 0, mbTo10Mb = 0, over10Mb = 0;

        foreach (var node in toc.Files)
        {
            long comp = node.CompressedLength;
            long len = node.Length;
            totalComp += comp;
            totalDecomp += len;
            if (comp == len) uncompressed++;

            if (len < 1024) under1Kb++;
            else if (len < 1024 * 1024) kbToMb++;
            else if (len < 10 * 1024 * 1024) mbTo10Mb++;
            else over10Mb++;
        }

        double ratio = totalDecomp > 0 ? totalComp / (double)totalDecomp : 0.0;
        return new LotusTocStatistics(
            toc.Directories.Count,
            toc.Files.Count,
            totalComp,
            totalDecomp,
            ratio,
            uncompressed,
            new LotusSizeDistribution(under1Kb, kbToMb, mbTo10Mb, over10Mb));
    }
}
