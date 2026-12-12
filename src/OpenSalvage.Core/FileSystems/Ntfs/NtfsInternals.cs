// M2 - internal helpers shared by NtfsVolume and MftRecordParser (all types are internal / Ntfs-prefixed).
using System.Buffers.Binary;
using System.Numerics;

namespace OpenSalvage.Core.FileSystems.Ntfs;

[Flags]
internal enum NtfsRecFlags : ushort
{
    None = 0, Parsed = 1, InUse = 2, Dir = 4, HasData = 8, Compressed = 0x10, Encrypted = 0x20,
    Sparse = 0x40, RunsBad = 0x80, HasAttrList = 0x100,
}

/// <summary>Compact per-record information kept for every MFT record while a volume is enumerated.</summary>
internal struct NtfsRec
{
    public ulong Parent;            // $FILE_NAME parent reference
    public long Created, Modified;  // UTC ticks
    public long DataSize, Valid;    // Valid = initialized size
    public long StartVcn;           // VCN of the first run piece held in Runs
    public string? Name;
    public long[]? Runs;            // (lcn, clusters) pairs; lcn = -1 means sparse. null = resident / none
    public byte[]? Resident;
    public ushort Seq;
    public NtfsRecFlags Flags;
    public byte CompExp;

    public readonly bool Is(NtfsRecFlags f) => (Flags & f) != 0;

    public static NtfsRec FromInfo(MftRecordInfo i, bool runsBad)
    {
        var r = new NtfsRec
        {
            Parent = i.ParentRef, Created = i.CreatedUtcTicks, Modified = i.ModifiedUtcTicks,
            DataSize = i.DataSize, Valid = i.ValidLength, StartVcn = i.DataStartVcn, Name = i.Name, Seq = i.Sequence,
            CompExp = (byte)Math.Clamp(i.CompressionUnitExponent, 0, 255),
        };
        var f = NtfsRecFlags.Parsed;
        if (i.InUse) f |= NtfsRecFlags.InUse;
        if (i.IsDirectory) f |= NtfsRecFlags.Dir;
        if (i.HasData) f |= NtfsRecFlags.HasData;
        if (i.Compressed) f |= NtfsRecFlags.Compressed;
        if (i.Encrypted) f |= NtfsRecFlags.Encrypted;
        if (i.Sparse) f |= NtfsRecFlags.Sparse;
        if (i.HasAttributeList) f |= NtfsRecFlags.HasAttrList;
        if (i.ResidentData != null) r.Resident = i.ResidentData;
        else if (i.Runs != null)
        {
            r.Runs = NtfsRuns.Pack(i.Runs);
            if (SizeExceedsAllocation(i)) runsBad = true;
        }
        if (runsBad) f |= NtfsRecFlags.RunsBad;
        r.Flags = f;
        return r;
    }

    // For plain (uncompressed, non-sparse) data the logical size can never exceed the allocated size.
    internal static bool SizeExceedsAllocation(MftRecordInfo i) =>
        i.DataStartVcn == 0 && !i.Compressed && !i.Sparse && i.DataSize > i.AllocatedSize;
}

internal static class NtfsRaw
{
    public const uint AttrStdInfo = 0x10, AttrList = 0x20, AttrFileName = 0x30, AttrVolumeName = 0x60, AttrData = 0x80;

    public static ushort U16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o));
    public static uint U32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(o));
    public static ulong U64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o));
    public static long I64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt64LittleEndian(s.Slice(o));

    /// <summary>Copies <paramref name="size"/> bytes of <paramref name="src"/> into <paramref name="dst"/> and applies the update
    /// sequence array. False when the record is torn (a sector's last two bytes differ from the update sequence number).</summary>
    public static bool ApplyFixups(ReadOnlySpan<byte> src, int size, Span<byte> dst)
    {
        if (src.Length < size || dst.Length < size || size < 512) return false;
        src.Slice(0, size).CopyTo(dst);
        int usaOff = U16(dst, 4), usaCnt = U16(dst, 6);
        if (usaCnt < 2 || usaOff < 0x28 || usaOff + usaCnt * 2 > size) return false;
        int stride = size / (usaCnt - 1);
        if (stride < 512 || (stride & 1) != 0) return false;
        ushort usn = U16(dst, usaOff);
        for (int i = 1; i < usaCnt; i++)
        {
            int end = i * stride;
            if (end > size) return false;
            int pos = end - 2;
            if (U16(dst, pos) != usn) return false;
            dst[pos] = dst[usaOff + 2 * i];
            dst[pos + 1] = dst[usaOff + 2 * i + 1];
        }
        return true;
    }

    /// <summary>Decodes an NTFS run list into (lcn, clusters) pairs (lcn = -1 for sparse). Keeps the valid prefix and returns
    /// false when the encoding is damaged (bad field sizes, zero length, LCN out of the 56-bit range).</summary>
    public static bool DecodeRuns(ReadOnlySpan<byte> data, List<(long Lcn, long Clusters)> runs)
    {
        int p = 0;
        long lcn = 0;
        while (p < data.Length)
        {
            byte h = data[p++];
            if (h == 0) return true;
            int ls = h & 0xF, os = h >> 4;
            if (ls == 0 || ls > 8 || os > 8) return false;
            if (p + ls + os > data.Length) return false;
            ulong lenU = 0;
            for (int k = 0; k < ls; k++) lenU |= (ulong)data[p + k] << (8 * k);
            p += ls;
            if (lenU == 0 || lenU > (1UL << 60)) return false;
            long len = (long)lenU;
            if (os == 0) { runs.Add((-1, len)); continue; }
            long delta = 0;
            for (int k = 0; k < os; k++) delta |= (long)data[p + k] << (8 * k);
            if (os < 8 && data[p + os - 1] >= 0x80) delta |= -1L << (8 * os);
            p += os;
            long next = unchecked(lcn + delta);
            if (next < 0 || next > (1L << 56) || (delta > 0 && next < lcn)) return false;
            lcn = next;
            runs.Add((lcn, len));
        }
        return true;
    }

    internal readonly struct Attr
    {
        public readonly uint Type;
        public readonly int Offset, Length, NameLength, NameOffset;
        public readonly bool NonResident;
        public readonly ushort Flags;
        public Attr(uint type, int offset, int length, bool nonResident, int nameLength, int nameOffset, ushort flags)
        { Type = type; Offset = offset; Length = length; NonResident = nonResident; NameLength = nameLength; NameOffset = nameOffset; Flags = flags; }
    }

    /// <summary>Reads and validates the attribute header at <paramref name="off"/>. False at the end marker or on any violation.</summary>
    public static bool TryReadAttr(ReadOnlySpan<byte> rec, int used, int off, out Attr a)
    {
        a = default;
        if (off < 0 || off + 0x18 > used || (off & 7) != 0) return false;
        uint type = U32(rec, off);
        if (type == 0xFFFFFFFF || type == 0 || (type & 0xF) != 0 || type > 0x1000) return false;
        uint len = U32(rec, off + 4);
        if (len < 0x18 || (len & 7) != 0 || len > (uint)(used - off)) return false;
        bool nr = rec[off + 8] != 0;
        if (nr && len < 0x40) return false;
        int nl = rec[off + 9], no = U16(rec, off + 10);
        if (nl > 0 && (no < 0x10 || no + nl * 2 > len)) return false;
        a = new Attr(type, off, (int)len, nr, nl, no, U16(rec, off + 0x0C));
        return true;
    }

    /// <summary>Finds the first unnamed attribute of <paramref name="type"/> in a fixed-up record.</summary>
    public static bool FindUnnamed(ReadOnlySpan<byte> fixedRec, int size, uint type, out Attr found)
    {
        found = default;
        if (size < 0x30) return false;
        int used = (int)Math.Min(U32(fixedRec, 0x18), (uint)size);
        int off = U16(fixedRec, 0x14);
        for (int guard = 0; guard < 512; guard++)
        {
            if (!TryReadAttr(fixedRec, used, off, out var a)) return false;
            if (a.Type == type && a.NameLength == 0) { found = a; return true; }
            off += a.Length;
        }
        return false;
    }
}

internal static class NtfsRuns
{
    /// <summary>Decodes a run list. Keeps the valid prefix and returns false when the encoding is damaged.</summary>
    public static bool Decode(ReadOnlySpan<byte> data, List<(long Lcn, long Clusters)> runs) => NtfsRaw.DecodeRuns(data, runs);

    public static long[] Pack(List<(long Lcn, long Clusters)> runs)
    {
        if (runs.Count == 0) return Array.Empty<long>();
        var a = new long[runs.Count * 2];
        for (int i = 0; i < runs.Count; i++) { a[2 * i] = runs[i].Lcn; a[2 * i + 1] = runs[i].Clusters; }
        return a;
    }

    /// <summary>Joins run pieces (each starting at its own VCN) into one run list. <paramref name="gap"/> is set when a piece is
    /// missing; the runs before the gap are returned. Overlapping/duplicate pieces are skipped.</summary>
    public static long[] Merge(List<(long Vcn, long[] Runs)> pieces, out bool gap)
    {
        gap = false;
        pieces.Sort(static (x, y) => x.Vcn.CompareTo(y.Vcn));
        var o = new List<long>();
        long cur = 0;
        foreach (var (vcn, runs) in pieces)
        {
            if (vcn < cur) continue;
            if (vcn > cur) { gap = true; break; }
            for (int i = 0; i + 1 < runs.Length; i += 2)
            {
                long len = runs[i + 1];
                if (len <= 0 || len > (1L << 60) - cur) { gap = true; return o.ToArray(); }
                o.Add(runs[i]); o.Add(len);
                cur += len;
            }
        }
        return o.ToArray();
    }

    /// <summary>Merges extension-record pieces into <paramref name="b"/> (data runs, sizes, a missing name/times).</summary>
    public static void MergeExtensions(ref NtfsRec b, List<(MftRecordInfo Info, bool Bad)> exts)
    {
        bool sized = b.Runs != null && b.StartVcn == 0;
        bool bad = b.Is(NtfsRecFlags.RunsBad);
        List<(long, long[])>? pieces = null;
        foreach (var (e, eBad) in exts)
        {
            if (b.Name == null && e.Name != null) { b.Name = e.Name; b.Parent = e.ParentRef; }
            if (e.IsDirectory && e.Name != null) b.Flags |= NtfsRecFlags.Dir;
            if (b.Created == 0) b.Created = e.CreatedUtcTicks;
            if (b.Modified == 0) b.Modified = e.ModifiedUtcTicks;
            if (b.Resident != null || !e.HasData || e.Runs == null) continue;
            pieces ??= new List<(long, long[])>();
            if (pieces.Count >= 4096) { bad = true; continue; }
            pieces.Add((e.DataStartVcn, Pack(e.Runs)));
            bad |= eBad;
            b.Flags |= NtfsRecFlags.HasData;
            if (e.DataStartVcn == 0 && !sized)
            {
                sized = true;
                b.DataSize = e.DataSize; b.Valid = e.ValidLength; b.CompExp = (byte)Math.Clamp(e.CompressionUnitExponent, 0, 255);
                if (e.Compressed) b.Flags |= NtfsRecFlags.Compressed;
                if (e.Encrypted) b.Flags |= NtfsRecFlags.Encrypted;
                if (e.Sparse) b.Flags |= NtfsRecFlags.Sparse;
                if (NtfsRec.SizeExceedsAllocation(e)) bad = true;
            }
        }
        if (pieces != null)
        {
            if (b.Runs != null) pieces.Add((b.StartVcn, b.Runs));
            var merged = Merge(pieces, out bool gap);
            b.Runs = merged;
            b.StartVcn = 0;
            if (gap) bad = true;
        }
        if (bad) b.Flags |= NtfsRecFlags.RunsBad;
    }
}



internal static class NtfsBitmap
{
    public static bool IsSet(byte[] bm, long bit) => bit >= 0 && (bit >> 3) < bm.Length && (bm[bit >> 3] & (1 << (int)(bit & 7))) != 0;

    public static long CountSet(byte[] bm, long start, long count)
    {
        long end = Math.Min(start + count, (long)bm.Length * 8);
        long i = start, c = 0;
        if (i < 0 || i >= end) return 0;
        while (i < end && (i & 7) != 0) { if (IsSet(bm, i)) c++; i++; }
        while (i + 8 <= end) { c += BitOperations.PopCount(bm[i >> 3]); i += 8; }
        while (i < end) { if (IsSet(bm, i)) c++; i++; }
        return c;
    }
}

/// <summary>Maps a logical byte range (an attribute's data) onto device extents; sparse extents read as zeros.</summary>
internal sealed class NtfsExtentMap
{
    private readonly long[] _logical, _dev, _len;
    public int Count => _len.Length;
    public long TotalLength { get; }

    private NtfsExtentMap(long[] logical, long[] dev, long[] len, long total) { _logical = logical; _dev = dev; _len = len; TotalLength = total; }

    /// <summary>Builds the map from (lcn, clusters) pairs; stops at the first invalid run (bad = true).</summary>
    public static NtfsExtentMap Build(long[] runs, long partitionOffset, int clusterSize, long limitClusters, bool allowSparse, out bool bad)
    {
        bad = false;
        var lo = new List<long>(); var dv = new List<long>(); var ln = new List<long>();
        long pos = 0, cs = clusterSize;
        for (int i = 0; i + 1 < runs.Length; i += 2)
        {
            long lcn = runs[i], len = runs[i + 1];
            if (len <= 0 || cs <= 0 || len > long.MaxValue / cs / 4 || pos > long.MaxValue / 4) { bad = true; break; }
            long bytes = len * cs;
            if (lcn == -1)
            {
                if (!allowSparse) { bad = true; break; }
                lo.Add(pos); dv.Add(-1); ln.Add(bytes);
            }
            else
            {
                if (lcn < 0 || lcn >= limitClusters || len > limitClusters - lcn) { bad = true; break; }
                lo.Add(pos); dv.Add(partitionOffset + lcn * cs); ln.Add(bytes);
            }
            pos += bytes;
        }
        return new NtfsExtentMap(lo.ToArray(), dv.ToArray(), ln.ToArray(), pos);
    }

    /// <summary>Reads <paramref name="dst"/>.Length bytes at logical offset; returns the bytes delivered (short at the end of the map
    /// or of the device).</summary>
    public int Read(IDiskReader disk, long logical, Span<byte> dst)
    {
        if (logical < 0 || _len.Length == 0) return 0;
        int lo = 0, hi = _len.Length - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_logical[mid] <= logical) { idx = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (idx < 0) return 0;
        int total = 0;
        while (total < dst.Length && idx < _len.Length)
        {
            long within = logical - _logical[idx];
            long avail = _len[idx] - within;
            if (avail <= 0) { idx++; continue; }
            int n = (int)Math.Min(avail, dst.Length - total);
            var part = dst.Slice(total, n);
            if (_dev[idx] < 0) part.Clear();
            else
            {
                int got = disk.Read(_dev[idx] + within, part);
                if (got < n) { total += Math.Max(got, 0); return total; }
            }
            total += n; logical += n;
            if (logical >= _logical[idx] + _len[idx]) idx++;
        }
        return total;
    }

    public List<(long Offset, long Length)> ToDeviceExtents()
    {
        var l = new List<(long, long)>();
        for (int i = 0; i < _len.Length; i++)
        {
            if (_dev[i] < 0) continue;
            if (l.Count > 0 && l[^1].Item1 + l[^1].Item2 == _dev[i]) l[^1] = (l[^1].Item1, l[^1].Item2 + _len[i]);
            else l.Add((_dev[i], _len[i]));
        }
        return l;
    }
}

internal static class NtfsTree
{
    public const int Root = -1, Orphan = -2, Skip = -3;

    /// <summary>Settles parent links in place. On entry parent[i] is a node index, Root, Orphan or Skip. On exit every non-skipped
    /// node reaches Root/Orphan without cycles; nodes below a skipped node are skipped; cycles are cut by re-parenting to Orphan.</summary>
    public static void Settle(int[] parent)
    {
        int n = parent.Length;
        var state = new byte[n];     // 0 new, 1 on current path, 2 done
        var path = new List<int>(64);
        for (int s = 0; s < n; s++)
        {
            if (state[s] != 0) continue;
            path.Clear();
            int cur = s;
            bool skip = false;
            while (true)
            {
                if (state[cur] == 2) { skip = parent[cur] == Skip; break; }
                if (state[cur] == 1) { parent[path[^1]] = Orphan; break; }
                if (parent[cur] == Skip) { state[cur] = 2; skip = true; break; }
                state[cur] = 1;
                path.Add(cur);
                int p = parent[cur];
                if (p < 0) break;
                if (path.Count > 8192) { parent[cur] = Orphan; break; }
                cur = p;
            }
            foreach (int x in path) { state[x] = 2; if (skip) parent[x] = Skip; }
        }
    }

    /// <summary>NTFS bumps a record's sequence number when it frees it, so children of a deleted folder carry the old sequence.</summary>
    public static bool SeqMatches(ushort parentSeq, bool parentInUse, ushort refSeq) =>
        refSeq == 0 || parentSeq == refSeq || (!parentInUse && parentSeq == (ushort)(refSeq + 1));
}

internal sealed class NtfsBuildCtx
{
    public long PartitionOffset;
    public int ClusterSize;
    public long LimitClusters;       // valid LCNs are [0, LimitClusters)
    public byte[]? Bitmap;
    public FileSource Source;
    public int VolumeIndex;
    public bool Orphan;              // item comes from an orphan MFT record (always deleted, no bitmap)
    public bool LocationKnown = true;
}

internal static class NtfsItems
{
    public static RecoveredItem Build(in NtfsRec r, long id, long parentId, NtfsBuildCtx c)
    {
        bool dir = r.Is(NtfsRecFlags.Dir);
        var it = new RecoveredItem
        {
            Id = id, ParentId = parentId, Name = r.Name ?? "", IsDirectory = dir,
            IsDeleted = c.Orphan || !r.Is(NtfsRecFlags.InUse),
            CreatedUtcTicks = r.Created, ModifiedUtcTicks = r.Modified,
            Source = c.Source, VolumeIndex = c.VolumeIndex,
        };
        if (dir) { it.Quality = c.Orphan ? Recoverability.Unknown : Recoverability.Good; return it; }

        long size = Math.Max(0, r.DataSize);
        it.Size = size;
        bool resident = r.Resident != null;
        bool encrypted = r.Is(NtfsRecFlags.Encrypted) && !resident;
        bool compressed = r.Is(NtfsRecFlags.Compressed) && !resident;
        bool sparseFlag = r.Is(NtfsRecFlags.Sparse) && !resident;
        bool bad = r.Is(NtfsRecFlags.RunsBad);
        string? locationNote = null;

        if (resident)
        {
            var rd = r.Resident!;
            it.ResidentData = size >= rd.Length ? rd : rd.AsSpan(0, (int)size).ToArray();
        }

        DataRun[] runs = Array.Empty<DataRun>();
        long covered = 0;
        int validPairs = 0;
        if (!resident && r.Runs != null && r.Runs.Length > 0 && r.StartVcn != 0)
        {
            bad = true;     // only a later piece of the run list is known (the VCN-0 piece is missing): location unusable
        }
        else if (!resident && r.Runs != null && r.Runs.Length > 0)
        {
            if (!c.LocationKnown) locationNote = "Partition not found — data location unknown";
            else
            {
                runs = MapRuns(r.Runs, c, out bool rangeBad, out covered, out validPairs);
                if (rangeBad)
                {
                    if (c.Orphan) { runs = Array.Empty<DataRun>(); validPairs = 0; covered = 0; }
                    bad = true;
                }
            }
        }
        it.Runs = runs;
        if (!resident && !compressed && runs.Length > 0 && covered < size) bad = true;   // runs do not cover the file

        if (compressed && runs.Length > 0)
        {
            int exp = r.CompExp >= 1 && r.CompExp <= 12 ? r.CompExp : 4;
            it.Compression = CompressionKind.Lznt1;
            it.CompressionUnitBytes = (int)Math.Min((long)c.ClusterSize << exp, int.MaxValue / 2);
        }

        if (r.ValidOk(size)) it.ValidLength = r.Valid;

        // ---- notes ----
        string? note = null;
        void Add(string s) => note = note == null ? s : note + "; " + s;
        if (compressed) Add("NTFS-compressed");
        if (encrypted) Add("EFS-encrypted: recovered content will be unreadable");
        if (sparseFlag) Add("sparse");
        if (locationNote != null) Add(locationNote);
        if (bad && !encrypted) Add("data run list damaged or incomplete");
        it.Note = note;

        // ---- quality ----
        if (size > 0 && runs.Length == 0 && !resident) it.Quality = Recoverability.NoData;
        else if (encrypted || bad) it.Quality = Recoverability.Poor;
        else if (!it.IsDeleted) it.Quality = Recoverability.Good;
        else if (resident) it.Quality = Recoverability.Good;
        else if (c.Bitmap == null || runs.Length == 0) it.Quality = c.Bitmap == null ? Recoverability.Unknown : Recoverability.Good;
        else it.Quality = BitmapQuality(r.Runs!, validPairs, size, compressed, c);
        return it;
    }

    private static bool ValidOk(this in NtfsRec r, long size) =>
        r.Resident == null && r.Valid >= 0 && r.Valid < size;

    private static Recoverability BitmapQuality(long[] runs, int pairs, long size, bool compressed, NtfsBuildCtx c)
    {
        long cs = c.ClusterSize;
        long need = compressed ? long.MaxValue : (size + cs - 1) / cs;
        long vcn = 0, used = 0, checkedClusters = 0;
        bool firstUsed = false, firstSeen = false;
        for (int p = 0; p < pairs && vcn < need; p++)
        {
            long lcn = runs[2 * p], len = runs[2 * p + 1];
            long take = Math.Min(len, need - vcn);
            vcn += take;
            if (lcn < 0) continue;
            if (!firstSeen) { firstSeen = true; firstUsed = NtfsBitmap.IsSet(c.Bitmap!, lcn); }
            used += NtfsBitmap.CountSet(c.Bitmap!, lcn, take);
            checkedClusters += take;
        }
        if (checkedClusters == 0) return Recoverability.Good;
        if (used == 0) return Recoverability.Good;
        return firstUsed ? Recoverability.Overwritten : Recoverability.Partial;
    }

    /// <summary>Maps (lcn, clusters) pairs to device byte ranges. Keeps the valid prefix; rangeBad when a run is invalid.</summary>
    private static DataRun[] MapRuns(long[] runs, NtfsBuildCtx c, out bool rangeBad, out long covered, out int validPairs)
    {
        int pairs = runs.Length / 2;
        var list = new DataRun[pairs];
        int n = 0;
        rangeBad = false; covered = 0;
        long cs = c.ClusterSize;
        for (int p = 0; p < pairs; p++)
        {
            long lcn = runs[2 * p], len = runs[2 * p + 1];
            if (len <= 0 || len > long.MaxValue / cs / 2) { rangeBad = true; break; }
            long bytes = len * cs;
            if (lcn == -1) list[n++] = new DataRun(0, bytes, true);
            else
            {
                if (lcn < 0 || lcn >= c.LimitClusters || len > c.LimitClusters - lcn) { rangeBad = true; break; }
                list[n++] = new DataRun(c.PartitionOffset + lcn * cs, bytes);
            }
            covered = covered > long.MaxValue / 2 ? covered : covered + bytes;
        }
        validPairs = n;
        if (n != pairs) Array.Resize(ref list, n);
        return list;
    }
}
