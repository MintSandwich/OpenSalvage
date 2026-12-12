// Finds the byte ranges of a disk that no partition covers (e.g. after "diskpart clean").
namespace OpenSalvage.Core.Partitions;

public static class UnallocatedSpace
{
    public const long MinGap = 8L << 20;

    /// <summary>Gaps of at least <paramref name="minGap"/> bytes not covered by <paramref name="parts"/> (overlaps allowed), in order.</summary>
    public static List<(long Offset, long Length)> Find(long diskLength, IEnumerable<(long Offset, long Length)> parts, long minGap = MinGap)
    {
        var gaps = new List<(long Offset, long Length)>();
        if (diskLength <= 0) return gaps;
        var iv = new List<(long S, long E)>();
        foreach (var (o, l) in parts)
        {
            if (l <= 0) continue;
            long s = Math.Max(0, o), e = Math.Min(diskLength, o + l);
            if (e > s) iv.Add((s, e));
        }
        iv.Sort((a, b) => a.S.CompareTo(b.S));
        long pos = 0;
        foreach (var (s, e) in iv)
        {
            if (s - pos >= minGap && s > pos) gaps.Add((pos, s - pos));
            if (e > pos) pos = e;
        }
        if (diskLength - pos >= minGap && diskLength > pos) gaps.Add((pos, diskLength - pos));
        return gaps;
    }

    public static List<(long Offset, long Length)> Find(long diskLength, IEnumerable<PartitionInfo> parts, long minGap = MinGap)
        => Find(diskLength, parts.Select(p => (p.Offset, p.Length)), minGap);
}
