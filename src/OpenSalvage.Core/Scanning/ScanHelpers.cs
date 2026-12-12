// M5 — internal helpers shared by ScanEngine (module prefix Scan*).
namespace OpenSalvage.Core.Scanning;

internal static class ScanHelpers
{
    /// <summary>True for exceptions a scanner may log and continue after (everything except cancel / device loss).</summary>
    public static bool IsRecoverable(Exception ex) => ex is not (OperationCanceledException or DeviceLostException);

    public static long AlignDown(long v, long step) => v / step * step;
    public static long AlignUp(long v, long step) => (v + step - 1) / step * step;

    public static long RoundUpPow2(long v)
    {
        long p = 1;
        while (p < v && p < (1L << 40)) p <<= 1;
        return p;
    }
}

/// <summary>Sorted, merged set of byte ranges with O(log n) membership test (MFT extents to skip).</summary>
internal sealed class ScanRangeSet
{
    private readonly List<(long Start, long End)> _r = new();

    public void Add(long start, long length)
    {
        if (start < 0 || length <= 0 || start > long.MaxValue - length) return;
        _r.Add((start, start + length));
        _r.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(long, long)>(_r.Count);
        foreach (var x in _r)
        {
            if (merged.Count > 0 && x.Start <= merged[^1].Item2)
                merged[^1] = (merged[^1].Item1, Math.Max(merged[^1].Item2, x.End));
            else merged.Add(x);
        }
        _r.Clear();
        foreach (var m in merged) _r.Add(m);
    }

    public bool Contains(long p)
    {
        int lo = 0, hi = _r.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_r[mid].Start <= p) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return found >= 0 && p < _r[found].End;
    }
}

/// <summary>Sink wrapper that remembers where listed files start so the carver does not duplicate them.</summary>
internal sealed class ScanKnownStartSink : IScanSink
{
    private readonly IScanSink _inner;
    private readonly HashSet<long> _starts;
    public ScanKnownStartSink(IScanSink inner, HashSet<long> starts) { _inner = inner; _starts = starts; }
    public long NewId() => _inner.NewId();
    public void Add(RecoveredItem item)
    {
        _inner.Add(item);
        long o = item.FirstDataOffset;
        if (o >= 0) _starts.Add(o);
    }
}
