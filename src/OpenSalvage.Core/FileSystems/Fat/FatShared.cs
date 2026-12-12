// M3 shared helpers for FAT12/16/32 and exFAT (internal, Fat*-prefixed).
using System.Buffers.Binary;
using System.Text;

namespace OpenSalvage.Core.FileSystems.Fat;

internal static class FatUtil
{
    public const int MaxDirBytes = 32 * 1024 * 1024;   // 1 048 576 entries of 32 bytes
    public const int MaxDirEntries = 1_000_000;
    public const int MaxDepth = 64;
    public const long MaxUsageCheck = 1 << 20;

    public static bool IsFatal(Exception e) => e is OperationCanceledException or DeviceLostException;
    public static bool IsPow2(long v) => v > 0 && (v & (v - 1)) == 0;
    public static bool IsAllZero(ReadOnlySpan<byte> s) => !s.ContainsAnyExcept((byte)0);

    public static string CleanName(string s)
    {
        bool dirty = false;
        foreach (char c in s) if (c < 0x20 || c == 0x7F) { dirty = true; break; }
        if (!dirty) return s;
        var a = s.ToCharArray();
        for (int i = 0; i < a.Length; i++) if (a[i] < 0x20 || a[i] == 0x7F) a[i] = '_';
        return new string(a);
    }

    /// <summary>True when the text is non-empty, has no control characters and no unpaired surrogates.</summary>
    public static bool IsPlausibleName(ReadOnlySpan<char> s, bool strictForbidden)
    {
        if (s.Length == 0) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20 || c == 0x7F) return false;
            if (strictForbidden && (c is '"' or '*' or '/' or ':' or '<' or '>' or '?' or '\\' or '|')) return false;
            if (char.IsHighSurrogate(c)) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(c)) return false;
        }
        return true;
    }

    /// <summary>Reads the concatenated runs (capped to maxBytes). A short read truncates the result.</summary>
    public static byte[] ReadRuns(IDiskReader disk, List<DataRun> runs, long maxBytes)
    {
        long total = 0;
        foreach (var r in runs) { total += r.Length; if (total >= maxBytes) { total = maxBytes; break; } }
        if (total <= 0) return Array.Empty<byte>();
        var buf = new byte[total];
        long pos = 0;
        foreach (var r in runs)
        {
            long want = Math.Min(r.Length, total - pos);
            if (want <= 0) break;
            long done = 0;
            while (done < want)
            {
                int chunk = (int)Math.Min(want - done, 8 << 20);
                int got = disk.Read(r.DeviceOffset + done, buf.AsSpan((int)(pos + done), chunk));
                if (got <= 0) { return buf.AsSpan(0, (int)(pos + done)).ToArray(); }
                done += got;
                if (got < chunk) return buf.AsSpan(0, (int)(pos + done)).ToArray();
            }
            pos += want;
        }
        return buf;
    }

    /// <summary>Single contiguous run starting at 'first', clamped to the volume.</summary>
    public static DataRun[] Contiguous(long first, long need, long clusterLimit, long dataBaseAbs, int cs, out bool clamped)
    {
        long count = Math.Min(need, clusterLimit - first);
        clamped = count < need;
        if (count <= 0 || first < 2) { clamped = true; return Array.Empty<DataRun>(); }
        return new[] { new DataRun(dataBaseAbs + (first - 2) * cs, count * cs) };
    }

    /// <summary>Deleted-file quality from the allocation state of the clusters covered by the runs.</summary>
    public static Recoverability UsageQuality(DataRun[] runs, long dataBaseAbs, int cs, Func<long, bool> isFree)
    {
        if (runs.Length == 0) return Recoverability.NoData;
        long checkedCount = 0; bool any = false;
        for (int r = 0; r < runs.Length; r++)
        {
            long first = (runs[r].DeviceOffset - dataBaseAbs) / cs + 2;
            long n = runs[r].Length / cs;
            for (long k = 0; k < n; k++)
            {
                if (!isFree(first + k))
                {
                    if (r == 0 && k == 0) return Recoverability.Overwritten;
                    any = true;
                }
                if (++checkedCount >= MaxUsageCheck) return any ? Recoverability.Partial : Recoverability.Good;
            }
        }
        return any ? Recoverability.Partial : Recoverability.Good;
    }

    public static string Latin1(ReadOnlySpan<byte> b) => Encoding.Latin1.GetString(b);
}

internal sealed class FatRunBuilder
{
    public readonly List<DataRun> Runs = new();
    public long Clusters;
    readonly long _base; readonly int _cs;
    public FatRunBuilder(long dataBaseAbs, int cs) { _base = dataBaseAbs; _cs = cs; }
    public void Add(long cluster)
    {
        long off = _base + (cluster - 2) * _cs;
        if (Runs.Count > 0)
        {
            var l = Runs[^1];
            if (l.DeviceOffset + l.Length == off) { Runs[^1] = l with { Length = l.Length + _cs }; Clusters++; return; }
        }
        Runs.Add(new DataRun(off, _cs));
        Clusters++;
    }
}

/// <summary>Lazy, paged view of FAT #1 (falls back to FAT #2 per page). kind: 12, 16, 32 (FAT32) or 64 (exFAT, 32-bit unmasked).</summary>
internal sealed class FatTable
{
    const int PageSize = 65536, MaxPages = 1024;   // <= 64 MiB cached
    readonly IDiskReader _disk;
    readonly long _off1, _off2, _len;
    readonly int _kind;
    readonly uint _eoc, _bad, _mask;
    readonly Dictionary<long, byte[]?> _pages = new();
    readonly Queue<long> _order = new();
    long _lastIdx = -1; byte[]? _lastPage;
    public readonly long ClusterLimit;      // valid clusters: 2 <= N < ClusterLimit

    public FatTable(IDiskReader disk, long off1, long off2, long len, int kind, long clusterLimit)
    {
        _disk = disk; _off1 = off1; _off2 = off2; _len = len; _kind = kind; ClusterLimit = clusterLimit;
        switch (kind)
        {
            case 12: _eoc = 0xFF8; _bad = 0xFF7; _mask = 0xFFF; break;
            case 16: _eoc = 0xFFF8; _bad = 0xFFF7; _mask = 0xFFFF; break;
            case 32: _eoc = 0x0FFFFFF8; _bad = 0x0FFFFFF7; _mask = 0x0FFFFFFF; break;
            default: _eoc = 0xFFFFFFF8; _bad = 0xFFFFFFF7; _mask = 0xFFFFFFFF; break;
        }
    }

    bool TryRead(long off, byte[] buf)
    {
        try { return _disk.Read(off, buf) == buf.Length; }
        catch (Exception e) when (!FatUtil.IsFatal(e)) { return false; }
    }

    byte[]? ReadPage(long idx)
    {
        long start = idx * PageSize;
        long n = Math.Min(PageSize, _len - start);
        if (n <= 0) return null;
        var buf = new byte[n];
        bool ok = TryRead(_off1 + start, buf);
        if (_off2 >= 0 && (!ok || FatUtil.IsAllZero(buf)))
        {
            var b2 = new byte[n];
            if (TryRead(_off2 + start, b2) && (!ok || !FatUtil.IsAllZero(b2))) { buf = b2; ok = true; }
        }
        return ok ? buf : null;
    }

    byte[]? Page(long idx)
    {
        if (idx == _lastIdx) return _lastPage;
        if (!_pages.TryGetValue(idx, out var pg))
        {
            pg = ReadPage(idx);
            if (_pages.Count >= MaxPages) _pages.Remove(_order.Dequeue());
            _pages[idx] = pg; _order.Enqueue(idx);
        }
        _lastIdx = idx; _lastPage = pg;
        return pg;
    }

    bool Copy(long pos, Span<byte> dst)
    {
        int done = 0;
        while (done < dst.Length)
        {
            long p = pos + done;
            var pg = Page(p / PageSize);
            if (pg == null) return false;
            int po = (int)(p % PageSize);
            if (po >= pg.Length) return false;
            int n = Math.Min(dst.Length - done, pg.Length - po);
            pg.AsSpan(po, n).CopyTo(dst[done..]);
            done += n;
        }
        return true;
    }

    /// <summary>Reads the raw entry for cluster c. False if outside the FAT or unreadable.</summary>
    public bool TryGet(long c, out uint value)
    {
        value = 0;
        if (c < 0) return false;
        Span<byte> b = stackalloc byte[4];
        switch (_kind)
        {
            case 12:
            {
                long pos = c + c / 2;
                if (!Copy(pos, b[..2])) return false;
                int v = b[0] | (b[1] << 8);
                value = (uint)((c & 1) != 0 ? v >> 4 : v & 0xFFF);
                return true;
            }
            case 16:
                if (!Copy(c * 2, b[..2])) return false;
                value = BinaryPrimitives.ReadUInt16LittleEndian(b);
                return true;
            default:
                if (!Copy(c * 4, b)) return false;
                value = BinaryPrimitives.ReadUInt32LittleEndian(b) & _mask;
                return true;
        }
    }

    public bool IsEoc(uint v) => v >= _eoc;
    public bool IsBad(uint v) => v == _bad;
    public bool IsValidCluster(long c) => c >= 2 && c < ClusterLimit;

    /// <summary>Unreadable entries count as free (state unknown).</summary>
    public bool IsFree(long c) => !TryGet(c, out var v) || v == 0;

    /// <summary>Follows the chain from 'first' adding clusters to rb until 'needed' clusters are collected or the chain ends/breaks.
    /// endedByEoc is true when the chain's end-of-chain marker was read after the last collected cluster.</summary>
    public void Follow(long first, long needed, FatRunBuilder rb, out bool endedByEoc)
    {
        endedByEoc = false;
        long c = first, steps = 0, maxSteps = ClusterLimit;
        while (rb.Clusters < needed)
        {
            if (c < 2 || c >= ClusterLimit || steps++ > maxSteps) return;
            rb.Add(c);
            if (rb.Clusters >= needed) return;
            if (!TryGet(c, out var next)) return;
            if (IsEoc(next)) { endedByEoc = true; return; }
            if (next == 0 || IsBad(next) || next == c) return;
            c = next;
        }
    }
}

/// <summary>Per-enumeration mutable state shared by the FAT and exFAT walkers.</summary>
internal sealed class FatEnumState
{
    public IScanSink Sink = null!;
    public long RootId;
    public int VolumeIndex;
    public OperationControl Ctl = null!;
    public OperationStatus Status = null!;
    public readonly Queue<FatDirJob> Queue = new();
    public readonly HashSet<long> Visited = new();
    public long Processed;

    public void Tick()
    {
        Interlocked.Increment(ref Status.Done);
        if ((++Processed & 255) == 0) Ctl.Checkpoint();
    }
}

internal sealed class FatDirJob
{
    public long ParentId;
    public long First;
    public bool Deleted;
    public int Depth;
    public bool IsRoot;
    public bool FixedRoot;      // FAT12/16 root region
    public bool PreferChain;    // live-flagged directory inside a deleted directory: try its FAT chain first
    public bool NoChain;        // exFAT
    public long DataLength;     // exFAT
}
