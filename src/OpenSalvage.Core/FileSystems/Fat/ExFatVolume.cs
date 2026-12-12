// M3 — exFAT volume enumeration (live and deleted entry sets, allocation bitmap based quality).
using System.Buffers.Binary;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage.Core.FileSystems.Fat;

public sealed class ExFatVolume : IFileSystemVolume
{
    const long MaxBitmapBytes = 64L * 1024 * 1024;

    readonly IDiskReader _disk;
    readonly long _partOffset, _length;
    readonly int _cs;
    readonly long _clusterCount, _limit;
    readonly long _dataBaseAbs;
    readonly uint _rootCluster;
    readonly FatTable _fat;
    string? _label;
    byte[]? _bitmap;

    public FsType Type => FsType.ExFat;
    public long PartitionOffset => _partOffset;
    public long Length => _length;
    public int ClusterSize => _cs;
    public string? Label => _label;

    ExFatVolume(IDiskReader disk, long partOffset, long length, int cs, long clusterCount, long dataBaseAbs, uint rootCluster, FatTable fat, string? label)
    {
        _disk = disk; _partOffset = partOffset; _length = length; _cs = cs; _clusterCount = clusterCount; _limit = clusterCount + 2;
        _dataBaseAbs = dataBaseAbs; _rootCluster = rootCluster; _fat = fat; _label = label;
    }

    public static ExFatVolume? TryOpen(IDiskReader disk, long partitionOffset, BootSectorInfo? boot = null)
    {
        try
        {
            if (partitionOffset < 0) return null;
            boot ??= FsDetector.Probe(disk, partitionOffset);
            if (boot == null || boot.Type != FsType.ExFat) return null;
            return Create(disk, partitionOffset, boot);
        }
        catch (Exception e) when (!FatUtil.IsFatal(e)) { return null; }
    }

    static ExFatVolume? Create(IDiskReader disk, long partOffset, BootSectorInfo b)
    {
        long bps = b.BytesPerSector, spc = b.SectorsPerCluster;
        if (bps < 512 || bps > 4096 || !FatUtil.IsPow2(bps) || spc < 1 || !FatUtil.IsPow2(spc)) return null;
        long cs = bps * spc;
        if (cs > 32L * 1024 * 1024) return null;
        if (b.FatOffsetSectors < 1 || b.FatLengthSectors < 1 || b.ClusterHeapOffsetSectors < 1 || b.ClusterCount < 1 || b.ClusterCount > 0xFFFFFFF5L) return null;
        if (b.RootDirCluster < 2 || b.RootDirCluster >= b.ClusterCount + 2) return null;

        long fatBytes = b.FatLengthSectors * bps;
        long clusterCount = Math.Min(b.ClusterCount, fatBytes / 4 - 2);
        if (clusterCount < 1) return null;
        long heap = b.ClusterHeapOffsetSectors * bps;
        long avail = disk.Length - partOffset;
        if (avail <= heap + cs) return null;
        long maxClusters = (avail - heap) / cs;
        if (clusterCount > maxClusters)
        {
            if (maxClusters < clusterCount / 2) return null;
            clusterCount = maxClusters;
        }
        if (b.RootDirCluster >= clusterCount + 2) return null;
        long fat1 = partOffset + b.FatOffsetSectors * bps;
        if (fat1 + fatBytes > disk.Length) return null;
        long fat2 = b.NumFats >= 2 ? fat1 + fatBytes : -1;
        long length = b.TotalSectors > 0 ? Math.Min(b.TotalSectors * bps, avail) : avail;
        var table = new FatTable(disk, fat1, fat2, fatBytes, 64, clusterCount + 2);
        return new ExFatVolume(disk, partOffset, length, (int)cs, clusterCount, partOffset + heap, b.RootDirCluster, table,
            string.IsNullOrWhiteSpace(b.Label) ? null : b.Label!.Trim());
    }

    long ClusterAbs(long c) => _dataBaseAbs + (c - 2) * _cs;

    /// <summary>Allocation state from the bitmap; unknown (no bitmap) counts as free.</summary>
    bool IsFree(long c)
    {
        var bm = _bitmap;
        if (bm == null) return true;
        long idx = c - 2;
        long bi = idx >> 3;
        if (idx < 0 || bi >= bm.Length) return true;
        return (bm[bi] & (1 << (int)(idx & 7))) == 0;
    }

    // ------------------------------------------------------------------ enumeration

    public void Enumerate(IScanSink sink, long rootId, int volumeIndex, OperationControl ctl, OperationStatus status)
    {
        status.SetPhase($"Reading FAT directories (partition at {Fmt.Size(_partOffset)})", 0, "files");
        var st = new FatEnumState { Sink = sink, RootId = rootId, VolumeIndex = volumeIndex, Ctl = ctl, Status = status };
        st.Visited.Add(_rootCluster);
        var root = new FatDirJob { ParentId = rootId, First = _rootCluster, IsRoot = true };
        try
        {
            var data = FatUtil.ReadRuns(_disk, LiveDirRuns(root), FatUtil.MaxDirBytes);
            ScanRootMeta(data);
            ParseDir(st, root, data);
        }
        catch (Exception e) when (!FatUtil.IsFatal(e))
        {
            Interlocked.Increment(ref status.Errors);
            status.AddLog($"exFAT: root directory failed: {e.Message}");
        }
        while (st.Queue.Count > 0)
        {
            ctl.Checkpoint();
            var job = st.Queue.Dequeue();
            try
            {
                var runs = job.Deleted ? DeletedDirRuns(job) : LiveDirRuns(job);
                if (runs == null || runs.Count == 0) continue;
                ParseDir(st, job, FatUtil.ReadRuns(_disk, runs, FatUtil.MaxDirBytes));
            }
            catch (Exception e) when (!FatUtil.IsFatal(e))
            {
                Interlocked.Increment(ref status.Errors);
                status.AddLog($"exFAT: directory at cluster {job.First} skipped: {e.Message}");
            }
        }
    }

    List<DataRun> LiveDirRuns(FatDirJob job)
    {
        long cap = FatUtil.MaxDirBytes / _cs + 1;
        if (job.NoChain && !job.IsRoot)
        {
            long need = Math.Min(cap, Math.Max(1, (Math.Min(job.DataLength, long.MaxValue - _cs) + _cs - 1) / _cs));
            return new List<DataRun>(FatUtil.Contiguous(job.First, need, _limit, _dataBaseAbs, _cs, out _));
        }
        var rb = new FatRunBuilder(_dataBaseAbs, _cs);
        _fat.Follow(job.First, cap, rb, out _);
        return rb.Runs;
    }

    bool LooksLikeDirStart(List<DataRun> runs)
    {
        if (runs.Count == 0) return false;
        var buf = new byte[64];
        try { if (_disk.Read(runs[0].DeviceOffset, buf) != buf.Length) return false; }
        catch (Exception e) when (!FatUtil.IsFatal(e)) { return false; }
        return (buf[0] == 0x85 || buf[0] == 0x05) && buf[1] >= 2 && buf[1] <= 18 && (buf[32] == 0xC0 || buf[32] == 0x40);
    }

    List<DataRun>? DeletedDirRuns(FatDirJob job)
    {
        long first = job.First;
        if (first < 2 || first >= _limit || job.DataLength <= 0) return null;
        long cap = FatUtil.MaxDirBytes / _cs + 1;
        long need = Math.Min(cap, (job.DataLength + _cs - 1) / _cs);
        if (job.PreferChain)
        {
            var live = LiveDirRuns(job);
            if (LooksLikeDirStart(live)) return live;
        }
        if (!IsFree(first)) return null;
        if (!job.NoChain)
        {
            var rb = new FatRunBuilder(_dataBaseAbs, _cs);
            _fat.Follow(first, need + 1, rb, out bool eoc);
            if (rb.Clusters == need && eoc && LooksLikeDirStart(rb.Runs)) return rb.Runs;
        }
        var runs = new List<DataRun>(FatUtil.Contiguous(first, need, _limit, _dataBaseAbs, _cs, out _));
        return LooksLikeDirStart(runs) ? runs : null;
    }

    // ------------------------------------------------------------------ root metadata (bitmap, label)

    void ScanRootMeta(byte[] data)
    {
        int n = Math.Min(data.Length / 32, FatUtil.MaxDirEntries);
        bool haveBitmap = false;
        for (int i = 0; i < n; i++)
        {
            var e = data.AsSpan(i * 32, 32);
            if (e[0] == 0) break;
            if (e[0] == 0x83 && _label == null)
            {
                int chars = Math.Min((int)e[1], 11);
                var sb = new System.Text.StringBuilder();
                for (int k = 0; k < chars; k++)
                {
                    char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(e[(2 + k * 2)..]);
                    if (c == 0) break;
                    sb.Append(c);
                }
                var l = FatUtil.CleanName(sb.ToString()).Trim();
                if (l.Length > 0) _label = l;
            }
            else if (e[0] == 0x81 && !haveBitmap && (e[1] & 1) == 0)
            {
                haveBitmap = true;
                try { LoadBitmap(BinaryPrimitives.ReadUInt32LittleEndian(e[20..]), BinaryPrimitives.ReadUInt64LittleEndian(e[24..])); }
                catch (Exception ex) when (!FatUtil.IsFatal(ex)) { _bitmap = null; }
            }
        }
    }

    void LoadBitmap(long first, ulong length)
    {
        long want = (_clusterCount + 7) / 8;
        long len = (long)Math.Min(length, (ulong)want);
        if (len <= 0 || len > MaxBitmapBytes || first < 2 || first >= _limit) return;
        long need = (len + _cs - 1) / _cs;
        var rb = new FatRunBuilder(_dataBaseAbs, _cs);
        _fat.Follow(first, need, rb, out _);
        List<DataRun> runs;
        if (rb.Clusters >= need) runs = rb.Runs;
        else runs = new List<DataRun>(FatUtil.Contiguous(first, need, _limit, _dataBaseAbs, _cs, out _));
        var bm = FatUtil.ReadRuns(_disk, runs, len);
        if (bm.Length > 0) _bitmap = bm;
    }

    // ------------------------------------------------------------------ directory parsing

    static ushort EntrySetChecksum(ReadOnlySpan<byte> set)
    {
        uint sum = 0;
        for (int i = 0; i < set.Length; i++)
        {
            if (i == 2 || i == 3) continue;
            sum = ((sum << 15) | (sum >> 1)) + set[i];
            sum &= 0xFFFF;
        }
        return (ushort)sum;
    }

    static long Stamp(uint ts, byte tenMs, byte off)
    {
        int? offMin = null;
        if ((off & 0x80) != 0) { int v = off & 0x7F; if (v >= 64) v -= 128; offMin = v * 15; }
        return TimeUtil.FromDos((ushort)(ts >> 16), (ushort)(ts & 0xFFFF), tenMs, offMin);
    }

    void ParseDir(FatEnumState st, FatDirJob job, byte[] data)
    {
        int n = Math.Min(data.Length / 32, FatUtil.MaxDirEntries);
        for (int i = 0; i < n; i++)
        {
            byte t = data[i * 32];
            if (t == 0) break;
            if (t != 0x85 && t != 0x05) continue;
            st.Tick();
            try
            {
                int used = HandleSet(st, job, data, i, n, t == 0x05);
                if (used > 1) i += used - 1;
            }
            catch (Exception ex) when (!FatUtil.IsFatal(ex)) { Interlocked.Increment(ref st.Status.Errors); }
        }
    }

    /// <summary>Returns the number of 32-byte entries consumed (0 or 1 = not a valid set).</summary>
    int HandleSet(FatEnumState st, FatDirJob job, byte[] data, int i, int n, bool deleted)
    {
        var f = data.AsSpan(i * 32, 32);
        int cnt = f[1];
        if (cnt < 2 || cnt > 18 || i + cnt >= n) return 0;
        var s = data.AsSpan((i + 1) * 32, 32);
        if (s[0] != (deleted ? 0x40 : 0xC0)) return 0;
        int nameLen = s[3], nameEntries = cnt - 1;
        if (nameLen < 1 || nameLen > nameEntries * 15) return 0;
        byte nameType = (byte)(deleted ? 0x41 : 0xC1);
        for (int k = 0; k < nameEntries; k++) if (data[(i + 2 + k) * 32] != nameType) return 0;
        // The checksum is not enforced: a mismatching but structurally plausible set is still accepted.
        _ = EntrySetChecksum(data.AsSpan(i * 32, (cnt + 1) * 32));

        var chars = new char[nameLen];
        for (int c = 0; c < nameLen; c++)
        {
            var ne = data.AsSpan((i + 2 + c / 15) * 32, 32);
            chars[c] = (char)BinaryPrimitives.ReadUInt16LittleEndian(ne[(2 + (c % 15) * 2)..]);
        }
        string name = new string(chars);
        if (deleted && !FatUtil.IsPlausibleName(name, true)) return 0;
        name = FatUtil.CleanName(name);

        ushort attr = BinaryPrimitives.ReadUInt16LittleEndian(f[4..]);
        bool isDir = (attr & 0x10) != 0;
        byte flags = s[1];
        bool noChain = (flags & 0x02) != 0;
        ulong valid = BinaryPrimitives.ReadUInt64LittleEndian(s[8..]);
        long first = BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
        ulong dlU = BinaryPrimitives.ReadUInt64LittleEndian(s[24..]);
        if (dlU > long.MaxValue) return 0;
        long dl = (long)dlU;
        bool effDeleted = deleted || job.Deleted;

        var item = new RecoveredItem
        {
            Id = st.Sink.NewId(),
            ParentId = job.ParentId,
            Name = name,
            IsDirectory = isDir,
            IsDeleted = effDeleted,
            Size = isDir ? 0 : dl,
            CreatedUtcTicks = Stamp(BinaryPrimitives.ReadUInt32LittleEndian(f[8..]), f[20], f[22]),
            ModifiedUtcTicks = Stamp(BinaryPrimitives.ReadUInt32LittleEndian(f[12..]), f[21], f[23]),
            Source = FileSource.ExFat,
            VolumeIndex = st.VolumeIndex,
        };
        if (isDir)
        {
            item.Quality = Recoverability.Good;
            st.Sink.Add(item);
            if (job.Depth < FatUtil.MaxDepth && first >= 2 && first < _limit && st.Visited.Add(first))
                st.Queue.Enqueue(new FatDirJob
                {
                    ParentId = item.Id, First = first, Deleted = effDeleted, Depth = job.Depth + 1,
                    NoChain = noChain, DataLength = dl, PreferChain = effDeleted && !deleted,
                });
            return cnt + 1;
        }
        if (valid < dlU) item.ValidLength = (long)valid;
        FileData(first, dl, noChain, effDeleted, effDeleted && !deleted, out var runs, out var q);
        item.Runs = runs; item.Quality = q;
        st.Sink.Add(item);
        return cnt + 1;
    }

    void FileData(long first, long dl, bool noChain, bool effDeleted, bool liveInDeleted, out DataRun[] runs, out Recoverability q)
    {
        runs = Array.Empty<DataRun>();
        if (dl == 0) { q = Recoverability.Good; return; }
        if (first < 2 || first >= _limit) { q = Recoverability.NoData; return; }
        long need = dl / _cs + (dl % _cs != 0 ? 1 : 0);
        bool tooBig = need > _clusterCount;
        if (tooBig) need = _clusterCount;

        if (!effDeleted || liveInDeleted)
        {
            if (noChain)
            {
                runs = FatUtil.Contiguous(first, need, _limit, _dataBaseAbs, _cs, out bool clamped);
                if (!clamped && !tooBig) { q = Recoverability.Good; return; }
                if (!effDeleted) { q = runs.Length == 0 ? Recoverability.NoData : Recoverability.Poor; return; }
            }
            else
            {
                var rb = new FatRunBuilder(_dataBaseAbs, _cs);
                _fat.Follow(first, need, rb, out _);
                runs = rb.Runs.ToArray();
                if (rb.Clusters >= need && !tooBig) { q = Recoverability.Good; return; }
                if (!effDeleted) { q = rb.Clusters == 0 ? Recoverability.NoData : Recoverability.Poor; return; }
            }
        }
        if (!noChain)
        {
            var rb = new FatRunBuilder(_dataBaseAbs, _cs);
            _fat.Follow(first, need + 1, rb, out bool eoc);
            if (rb.Clusters == need && eoc && !tooBig)
            {
                runs = rb.Runs.ToArray();
                q = FatUtil.UsageQuality(runs, _dataBaseAbs, _cs, IsFree);
                return;
            }
        }
        runs = FatUtil.Contiguous(first, need, _limit, _dataBaseAbs, _cs, out bool clamp2);
        q = FatUtil.UsageQuality(runs, _dataBaseAbs, _cs, IsFree);
        if (q == Recoverability.Good && (clamp2 || tooBig)) q = Recoverability.Poor;
    }
}
