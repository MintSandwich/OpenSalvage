// M2 - NTFS volume: locates the $MFT, enumerates every file/folder (existing and deleted) and rebuilds orphan trees.
// Everything is read through IDiskReader.Read only (strictly read-only); item data is described by device offsets (Runs) or
// resident bytes so that file contents can be recovered later.
using System.Buffers.Binary;
using System.Text;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage.Core.FileSystems.Ntfs;

public sealed class NtfsVolume : IFileSystemVolume
{
    private const int MaxRecords = 1 << 26;                 // 67M records (64 GiB of MFT): hard memory cap
    private const long MaxBitmapBytes = 512L << 20;
    private const int MaxAttrListBytes = 16 << 20;
    private const ulong RefMask = 0x0000FFFFFFFFFFFFUL;

    private readonly IDiskReader _disk;
    private readonly long _partitionOffset;
    private readonly int _clusterSize;
    private readonly long _totalClusters;
    private readonly long _length;
    private readonly NtfsExtentMap _mftMap;
    private readonly long _recordCount;
    private readonly List<(long Offset, long Length)> _extents;
    private readonly string? _label;

    public FsType Type => FsType.Ntfs;
    public long PartitionOffset => _partitionOffset;
    public long Length => _length;
    public int ClusterSize => _clusterSize;
    public string? Label => _label;
    public int MftRecordSize { get; }
    public IReadOnlyList<(long Offset, long Length)> MftExtents => _extents;

    private NtfsVolume(IDiskReader disk, long partitionOffset, int clusterSize, long totalClusters, long length, int recSize,
                       NtfsExtentMap map, long recordCount, string? label)
    {
        _disk = disk; _partitionOffset = partitionOffset; _clusterSize = clusterSize; _totalClusters = totalClusters;
        _length = length; MftRecordSize = recSize; _mftMap = map; _recordCount = recordCount; _label = label;
        _extents = map.ToDeviceExtents();
    }

    private static bool IsFatal(Exception e) => e is OperationCanceledException or DeviceLostException;

    // ------------------------------------------------------------------------------------------------------------
    //  TryOpen
    // ------------------------------------------------------------------------------------------------------------

    public static NtfsVolume? TryOpen(IDiskReader disk, long partitionOffset, BootSectorInfo? boot = null)
    {
        try { return OpenCore(disk, partitionOffset, boot); }
        catch (Exception ex) when (!IsFatal(ex)) { return null; }
    }

    private static NtfsVolume? OpenCore(IDiskReader disk, long partitionOffset, BootSectorInfo? boot)
    {
        if (disk == null || partitionOffset < 0) return null;
        boot ??= FsDetector.Probe(disk, partitionOffset);
        if (boot == null || boot.Type != FsType.Ntfs) return null;
        int bps = boot.BytesPerSector, spc = boot.SectorsPerCluster;
        if (bps < 256 || bps > 4096 || (bps & (bps - 1)) != 0 || spc < 1) return null;
        long cs = (long)bps * spc;
        if (cs > (1 << 26)) return null;
        int clusterSize = (int)cs;
        long totalClusters = boot.TotalSectors / spc;
        long avail = disk.Length > partitionOffset ? disk.Length - partitionOffset : 0;
        if (totalClusters <= 0 && avail > 0) totalClusters = avail / cs;
        if (totalClusters <= 0) return null;

        foreach (long lcn in new[] { boot.MftLcn, boot.MftMirrLcn })
        {
            if (lcn <= 0 || lcn >= totalClusters) continue;
            var m = LoadMft(disk, partitionOffset, clusterSize, totalClusters, lcn, lcn == boot.MftLcn);
            if (m == null) continue;
            long total = Math.Min(m.Value.DataSize, m.Value.Map.TotalLength);
            long count = Math.Min(total / m.Value.RecSize, MaxRecords);
            if (count < 16) continue;
            string? label = ReadLabel(disk, m.Value.Map, m.Value.RecSize) ?? boot.Label;
            if (label != null) label = label.Trim('\0', ' ');
            if (string.IsNullOrEmpty(label)) label = null;
            long length = boot.TotalSectors * bps + bps;
            return new NtfsVolume(disk, partitionOffset, clusterSize, totalClusters, length, m.Value.RecSize, m.Value.Map, count, label);
        }
        return null;
    }

    private readonly record struct MftLoad(int RecSize, NtfsExtentMap Map, long DataSize);

    private static MftLoad? LoadMft(IDiskReader disk, long partitionOffset, int clusterSize, long totalClusters, long lcn, bool strict)
    {
        long off = partitionOffset + lcn * clusterSize;
        var head = new byte[0x40];
        if (disk.Read(off, head) < head.Length) return null;
        int recSize = MftRecordParser.GetRecordSize(head);
        if (recSize == 0) return null;
        var raw = new byte[recSize];
        if (disk.Read(off, raw) < recSize) return null;
        var info = MftRecordParser.ParseCore(raw, out _);
        if (info == null || info.BaseRecordRef != 0 || !info.HasData || info.Runs == null) return null;
        if (info.RecordNumber != uint.MaxValue && info.RecordNumber != 0) return null;
        if (info.Name != null && !string.Equals(info.Name, "$MFT", StringComparison.OrdinalIgnoreCase)) return null;
        var fx = new byte[recSize];
        if (!NtfsRaw.ApplyFixups(raw, recSize, fx)) return null;

        var pieces = new List<(long Vcn, long[] Runs)> { (info.DataStartVcn, NtfsRuns.Pack(info.Runs)) };
        bool sized = info.DataStartVcn == 0;
        long dataSize = sized ? info.DataSize : 0;

        if (info.HasAttributeList)
        {
            var list = ReadAttributeList(disk, fx, recSize, partitionOffset, clusterSize, totalClusters);
            if (list != null)
            {
                var pending = ParseListRecords(list, 0);
                for (int pass = 0; pass < 64 && pending.Count > 0 && pieces.Count < 4096; pass++)
                {
                    var merged = NtfsRuns.Merge(new List<(long, long[])>(pieces), out _);
                    var map = NtfsExtentMap.Build(merged, partitionOffset, clusterSize, totalClusters, false, out _);
                    bool progress = false;
                    for (int k = pending.Count - 1; k >= 0; k--)
                    {
                        uint rn = pending[k];
                        long lo = (long)rn * recSize;
                        if (lo + recSize > map.TotalLength) continue;
                        var r2 = new byte[recSize];
                        if (map.Read(disk, lo, r2) < recSize) continue;
                        pending.RemoveAt(k);
                        progress = true;
                        var i2 = MftRecordParser.ParseCore(r2, out _);
                        if (i2 == null || i2.BaseRecordRef == 0 || (i2.BaseRecordRef & RefMask) != 0) continue;
                        if (i2.RecordNumber != uint.MaxValue && i2.RecordNumber != rn) continue;
                        if (!i2.HasData || i2.Runs == null) continue;
                        pieces.Add((i2.DataStartVcn, NtfsRuns.Pack(i2.Runs)));
                        if (i2.DataStartVcn == 0 && !sized) { sized = true; dataSize = i2.DataSize; }
                    }
                    if (!progress) break;
                }
            }
        }

        var runs = NtfsRuns.Merge(pieces, out _);
        var finalMap = NtfsExtentMap.Build(runs, partitionOffset, clusterSize, totalClusters, false, out _);
        if (finalMap.TotalLength < recSize * 16L) return null;
        if (!sized || dataSize <= 0) dataSize = finalMap.TotalLength;
        // sanity (primary copy only): logical record 0 of the assembled MFT must be a valid record again
        var chk = new byte[0x40];
        if (finalMap.Read(disk, 0, chk) < chk.Length) return null;
        if (strict && MftRecordParser.GetRecordSize(chk) != recSize) return null;
        return new MftLoad(recSize, finalMap, dataSize);
    }

    private static string? ReadLabel(IDiskReader disk, NtfsExtentMap map, int recSize)
    {
        try
        {
            var raw = new byte[recSize];
            if (map.Read(disk, 3L * recSize, raw) < recSize) return null;
            if (MftRecordParser.GetRecordSize(raw) != recSize) return null;
            var fx = new byte[recSize];
            if (!NtfsRaw.ApplyFixups(raw, recSize, fx)) return null;
            if (!NtfsRaw.FindUnnamed(fx, recSize, NtfsRaw.AttrVolumeName, out var a) || a.NonResident) return null;
            long vl = NtfsRaw.U32(fx, a.Offset + 0x10);
            int vo = NtfsRaw.U16(fx, a.Offset + 0x14);
            if (vl <= 0 || vl > 512 || vo + vl > a.Length) return null;
            return Encoding.Unicode.GetString(fx, a.Offset + vo, (int)(vl & ~1L));
        }
        catch (Exception ex) when (!IsFatal(ex)) { return null; }
    }

    /// <summary>Returns the value of the (unnamed) $ATTRIBUTE_LIST of a fixed-up record, resident or non-resident (cap 16 MiB).</summary>
    private static byte[]? ReadAttributeList(IDiskReader disk, byte[] fx, int recSize, long partitionOffset, int clusterSize, long totalClusters)
    {
        if (!NtfsRaw.FindUnnamed(fx, recSize, NtfsRaw.AttrList, out var a)) return null;
        if (!a.NonResident)
        {
            long vl = NtfsRaw.U32(fx, a.Offset + 0x10);
            int vo = NtfsRaw.U16(fx, a.Offset + 0x14);
            if (vl <= 0 || vo < 0x18 || vo + vl > a.Length) return null;
            return fx.AsSpan(a.Offset + vo, (int)vl).ToArray();
        }
        int ro = NtfsRaw.U16(fx, a.Offset + 0x20);
        if (ro < 0x40 || ro >= a.Length) return null;
        ulong sz = NtfsRaw.U64(fx, a.Offset + 0x30);
        if (sz == 0 || sz > MaxAttrListBytes) return null;
        var runs = new List<(long, long)>();
        NtfsRaw.DecodeRuns(fx.AsSpan(a.Offset + ro, a.Length - ro), runs);
        var map = NtfsExtentMap.Build(NtfsRuns.Pack(runs), partitionOffset, clusterSize, totalClusters, true, out _);
        int n = (int)Math.Min((long)sz, map.TotalLength);
        if (n <= 0) return null;
        var buf = new byte[n];
        int got = map.Read(disk, 0, buf);
        return got == n ? buf : buf.AsSpan(0, Math.Max(got, 0)).ToArray();
    }

    /// <summary>Record numbers (other than <paramref name="self"/>) holding unnamed $DATA pieces, ordered by start VCN, unique.</summary>
    private static List<uint> ParseListRecords(byte[] list, uint self)
    {
        var entries = new List<(long Vcn, uint Rec)>();
        var seen = new HashSet<uint>();
        int p = 0;
        while (p + 0x1A <= list.Length && entries.Count < 65536)
        {
            int elen = NtfsRaw.U16(list, p + 4);
            if (elen < 0x1A || elen > list.Length - p) break;
            uint type = NtfsRaw.U32(list, p);
            int nameLen = list[p + 6];
            if (type == NtfsRaw.AttrData && nameLen == 0)
            {
                long vcn = (long)Math.Min(NtfsRaw.U64(list, p + 8), (ulong)long.MaxValue);
                ulong fr = NtfsRaw.U64(list, p + 0x10) & RefMask;
                if (fr != self && fr <= uint.MaxValue && seen.Add((uint)fr)) entries.Add((vcn, (uint)fr));
            }
            p += (elen + 7) & ~7;
        }
        entries.Sort(static (x, y) => x.Vcn.CompareTo(y.Vcn));
        var res = new List<uint>(entries.Count);
        foreach (var e in entries) res.Add(e.Rec);
        return res;
    }

    // ------------------------------------------------------------------------------------------------------------
    //  Enumerate
    // ------------------------------------------------------------------------------------------------------------

    public void Enumerate(IScanSink sink, long rootId, int volumeIndex, OperationControl ctl, OperationStatus status)
    {
        int count = (int)Math.Min(_recordCount, MaxRecords);
        int recSize = MftRecordSize;
        status.SetPhase($"Reading MFT (partition at {Fmt.Size(_partitionOffset)})", count, "records");

        NtfsRec[] recs;
        try { recs = new NtfsRec[count]; }
        catch (OutOfMemoryException)
        {
            status.AddLog($"MFT of partition at {Fmt.Size(_partitionOffset)} has too many records to hold in memory ({count:N0}).");
            Interlocked.Increment(ref status.Errors);
            return;
        }

        // ---- 1. read + parse every record ----
        var exts = new Dictionary<uint, List<(MftRecordInfo Info, bool Bad)>>();
        int chunkRecs = Math.Max(1, (4 << 20) / recSize);
        var buf = new byte[chunkRecs * recSize];
        for (long first = 0; first < count; first += chunkRecs)
        {
            ctl.Checkpoint();
            int n = (int)Math.Min(chunkRecs, count - first);
            int got = _mftMap.Read(_disk, first * recSize, buf.AsSpan(0, n * recSize));
            int have = got / recSize;
            for (int k = 0; k < have; k++)
            {
                if ((k & 1023) == 1023) ctl.Checkpoint();
                var rs = new ReadOnlySpan<byte>(buf, k * recSize, recSize);
                if (BinaryPrimitives.ReadUInt32LittleEndian(rs) != 0x454C4946) continue;
                var info = MftRecordParser.ParseCore(rs, out bool runsBad);
                if (info == null) continue;
                long idx = first + k;
                if (info.RecordNumber != uint.MaxValue && info.RecordNumber != idx) continue;
                if (info.BaseRecordRef != 0)
                {
                    ulong bn = info.BaseRecordRef & RefMask;
                    if (bn >= (ulong)count) continue;
                    if (!exts.TryGetValue((uint)bn, out var l)) exts[(uint)bn] = l = new List<(MftRecordInfo, bool)>(2);
                    if (l.Count < 4096) l.Add((info, runsBad));
                }
                else recs[idx] = NtfsRec.FromInfo(info, runsBad);
            }
            Interlocked.Add(ref status.Done, have);
            if (have < n) break;
        }

        // ---- 2. merge extension records into their base records ----
        foreach (var kv in exts)
        {
            ctl.Checkpoint();
            uint bn = kv.Key;
            ref NtfsRec b = ref recs[bn];
            if (!b.Is(NtfsRecFlags.Parsed)) continue;
            List<(MftRecordInfo Info, bool Bad)>? ok = null;
            foreach (var e in kv.Value)
            {
                ushort eseq = (ushort)(e.Info.BaseRecordRef >> 48);
                if (e.Info.InUse != b.Is(NtfsRecFlags.InUse)) continue;
                if (!NtfsTree.SeqMatches(b.Seq, b.Is(NtfsRecFlags.InUse), eseq)) continue;
                (ok ??= new()).Add(e);
            }
            if (ok != null) NtfsRuns.MergeExtensions(ref b, ok);
        }
        exts.Clear();

        // ---- 3. $Bitmap ----
        var bitmap = LoadBitmap(recs);

        // ---- 4. build the tree ----
        status.SetPhase("Building file list", count, "records");
        var parent = new int[count];
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0xFFFF) ctl.Checkpoint();
            ref NtfsRec r = ref recs[i];
            if (!r.Is(NtfsRecFlags.Parsed) || i < 24 || r.Name == null) { parent[i] = NtfsTree.Skip; continue; }
            ulong pnum = r.Parent & RefMask;
            ushort pseq = (ushort)(r.Parent >> 48);
            if (pnum == 5) { parent[i] = NtfsTree.Root; continue; }
            if (pnum >= (ulong)count || pnum == (ulong)i) { parent[i] = NtfsTree.Orphan; continue; }
            if (pnum < 24) { parent[i] = NtfsTree.Skip; continue; }           // child of $Extend / another metafile
            ref NtfsRec p = ref recs[(int)pnum];
            if (!p.Is(NtfsRecFlags.Parsed) || !p.Is(NtfsRecFlags.Dir) || p.Name == null ||
                !NtfsTree.SeqMatches(p.Seq, p.Is(NtfsRecFlags.InUse), pseq)) { parent[i] = NtfsTree.Orphan; continue; }
            parent[i] = (int)pnum;
        }
        NtfsTree.Settle(parent);

        // ---- 5. emit ----
        var ids = new long[count];
        long orphanId = 0;
        for (int i = 0; i < count; i++)
        {
            int pc = parent[i];
            if (pc == NtfsTree.Skip) continue;
            ids[i] = sink.NewId();
            if (pc == NtfsTree.Orphan && orphanId == 0)
            {
                orphanId = sink.NewId();
                sink.Add(new RecoveredItem
                {
                    Id = orphanId, ParentId = rootId, Name = "Lost & found (orphans)", IsDirectory = true, IsDeleted = true,
                    Source = FileSource.Ntfs, Quality = Recoverability.Unknown, VolumeIndex = volumeIndex,
                    Note = "Files whose parent folder could not be found",
                });
            }
        }

        var c = new NtfsBuildCtx
        {
            PartitionOffset = _partitionOffset, ClusterSize = _clusterSize, LimitClusters = _totalClusters, Bitmap = bitmap,
            Source = FileSource.Ntfs, VolumeIndex = volumeIndex, Orphan = false,
        };
        status.SetPhase("Building file list", count, "records");
        int sinceCheck = 0;
        for (int i = 0; i < count; i++)
        {
            if (ids[i] == 0) continue;
            if (++sinceCheck >= 256) { sinceCheck = 0; ctl.Checkpoint(); Interlocked.Add(ref status.Done, 256); }
            try
            {
                int pc = parent[i];
                long parentId = pc == NtfsTree.Root ? rootId : pc == NtfsTree.Orphan ? orphanId : ids[pc];
                sink.Add(NtfsItems.Build(in recs[i], ids[i], parentId, c));
                recs[i] = default;
            }
            catch (Exception ex) when (!IsFatal(ex) && ex is not InvalidOperationException)
            {
                Interlocked.Increment(ref status.Errors);
            }
        }
        status.Done = count;
    }

    private byte[]? LoadBitmap(NtfsRec[] recs)
    {
        try
        {
            if (recs.Length <= 6) return null;
            ref NtfsRec b = ref recs[6];
            if (!b.Is(NtfsRecFlags.Parsed) || b.Is(NtfsRecFlags.RunsBad) || b.DataSize <= 0 || b.DataSize > MaxBitmapBytes) return null;
            if (b.Resident != null) return b.Resident.Length >= b.DataSize ? b.Resident.AsSpan(0, (int)b.DataSize).ToArray() : null;
            if (b.Runs == null || b.Runs.Length == 0) return null;
            var map = NtfsExtentMap.Build(b.Runs, _partitionOffset, _clusterSize, _totalClusters, true, out bool bad);
            if (bad || map.TotalLength < b.DataSize) return null;
            var bm = new byte[b.DataSize];
            return map.Read(_disk, 0, bm) == bm.Length ? bm : null;
        }
        catch (Exception ex) when (!IsFatal(ex)) { return null; }
    }

    // ------------------------------------------------------------------------------------------------------------
    //  EmitOrphans
    // ------------------------------------------------------------------------------------------------------------

    public static void EmitOrphans(IDiskReader disk, IReadOnlyList<PendingMftRecord> records, long partitionOffset,
        long partitionLength, int clusterSize, IScanSink sink, long rootId, int volumeIndex, OperationControl ctl, OperationStatus status)
    {
        if (records == null || records.Count == 0) return;
        int total = records.Count;
        status.SetPhase("Rebuilding folders from orphan MFT records", total, "records");

        // 1. dedupe by (RecordNumber, Sequence), split base / extension records
        var nodes = new List<MftRecordInfo>();
        var seen = new HashSet<ulong>();
        var exts = new Dictionary<uint, List<(MftRecordInfo Info, bool Bad)>>();
        for (int i = 0; i < total; i++)
        {
            if ((i & 4095) == 4095) { ctl.Checkpoint(); Interlocked.Add(ref status.Done, 4096); }
            var rec = records[i]?.Record;
            if (rec == null) continue;
            if (rec.BaseRecordRef != 0)
            {
                ulong bn = rec.BaseRecordRef & RefMask;
                if (bn >= 24 && bn <= uint.MaxValue)
                {
                    if (!exts.TryGetValue((uint)bn, out var l)) exts[(uint)bn] = l = new List<(MftRecordInfo, bool)>(2);
                    if (l.Count < 4096) l.Add((rec, false));
                }
                continue;
            }
            if (rec.RecordNumber != uint.MaxValue)
            {
                if (rec.RecordNumber < 24) continue;
                if (!seen.Add(((ulong)rec.RecordNumber << 16) | rec.Sequence)) continue;
            }
            nodes.Add(rec);
        }
        ctl.Checkpoint();

        // 2. node records + merge of extension records
        int n = nodes.Count;
        var recs = new NtfsRec[n];
        var byNum = new Dictionary<uint, List<int>>();
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 4095) ctl.Checkpoint();
            var info = nodes[i];
            recs[i] = NtfsRec.FromInfo(info, false);
            if (info.RecordNumber == uint.MaxValue) continue;
            if (exts.TryGetValue(info.RecordNumber, out var el))
            {
                var ok = new List<(MftRecordInfo, bool)>();
                foreach (var e in el)
                    if (NtfsTree.SeqMatches(info.Sequence, info.InUse, (ushort)(e.Info.BaseRecordRef >> 48))) ok.Add(e);
                if (ok.Count > 0) NtfsRuns.MergeExtensions(ref recs[i], ok);
            }
            if (recs[i].Name != null && recs[i].Is(NtfsRecFlags.Dir))
            {
                if (!byNum.TryGetValue(info.RecordNumber, out var bl)) byNum[info.RecordNumber] = bl = new List<int>(1);
                bl.Add(i);
            }
        }
        exts.Clear();

        // 3. parent resolution
        var parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 4095) ctl.Checkpoint();
            ref NtfsRec r = ref recs[i];
            if (r.Name == null) { parent[i] = NtfsTree.Skip; continue; }
            ulong pnum = r.Parent & RefMask;
            ushort pseq = (ushort)(r.Parent >> 48);
            if (pnum == 5) { parent[i] = NtfsTree.Root; continue; }
            if (pnum < 24) { parent[i] = NtfsTree.Skip; continue; }
            int best = -1;
            if (pnum <= uint.MaxValue && byNum.TryGetValue((uint)pnum, out var cands))
            {
                foreach (int ci in cands)
                {
                    if (ci == i) continue;
                    ref NtfsRec p = ref recs[ci];
                    if (!NtfsTree.SeqMatches(p.Seq, p.Is(NtfsRecFlags.InUse), pseq)) continue;
                    if (p.Seq == pseq) { best = ci; break; }
                    if (best < 0) best = ci;
                }
            }
            parent[i] = best >= 0 ? best : NtfsTree.Root;     // unresolved: directly under the root node
        }
        NtfsTree.Settle(parent);

        // 4. emit
        bool located = partitionOffset >= 0 && clusterSize > 0;
        long limit = 0;
        if (located)
        {
            long plen = partitionLength > 0 ? partitionLength : Math.Max(0, disk.Length - partitionOffset);
            limit = plen / clusterSize;
        }
        var c = new NtfsBuildCtx
        {
            PartitionOffset = Math.Max(0, partitionOffset), ClusterSize = clusterSize > 0 ? clusterSize : 4096, LimitClusters = limit,
            Bitmap = null, Source = FileSource.NtfsOrphan, VolumeIndex = volumeIndex, Orphan = true, LocationKnown = located && limit > 0,
        };
        var ids = new long[n];
        for (int i = 0; i < n; i++) if (parent[i] != NtfsTree.Skip) ids[i] = sink.NewId();
        int since = 0;
        for (int i = 0; i < n; i++)
        {
            if (ids[i] == 0) continue;
            if (++since >= 4096) { since = 0; ctl.Checkpoint(); }
            try
            {
                int pc = parent[i];
                long parentId = pc < 0 ? rootId : ids[pc];
                sink.Add(NtfsItems.Build(in recs[i], ids[i], parentId, c));
                recs[i] = default;
            }
            catch (Exception ex) when (!IsFatal(ex) && ex is not InvalidOperationException)
            {
                Interlocked.Increment(ref status.Errors);
            }
        }
        status.Done = total;
    }
}
