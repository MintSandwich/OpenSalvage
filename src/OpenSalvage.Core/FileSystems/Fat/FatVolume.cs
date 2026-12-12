// M3 — FAT12/16/32 volume enumeration (live and deleted entries, long names, deleted directories).
using System.Buffers.Binary;
using System.Text;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage.Core.FileSystems.Fat;

public sealed class FatVolume : IFileSystemVolume
{
    static readonly int[] LfnOffsets = { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };

    readonly IDiskReader _disk;
    readonly FsType _type;
    readonly long _partOffset, _length;
    readonly int _cs;
    readonly long _clusterCount, _limit;
    readonly long _dataBaseAbs;      // absolute offset of cluster 2
    readonly long _rootAbs, _rootBytes;
    readonly uint _rootCluster;
    readonly FatTable _fat;
    string? _label;

    public FsType Type => _type;
    public long PartitionOffset => _partOffset;
    public long Length => _length;
    public int ClusterSize => _cs;
    public string? Label => _label;

    FatVolume(IDiskReader disk, FsType type, long partOffset, long length, int cs, long clusterCount, long dataBaseAbs,
              long rootAbs, long rootBytes, uint rootCluster, FatTable fat, string? label)
    {
        _disk = disk; _type = type; _partOffset = partOffset; _length = length; _cs = cs; _clusterCount = clusterCount;
        _limit = clusterCount + 2; _dataBaseAbs = dataBaseAbs; _rootAbs = rootAbs; _rootBytes = rootBytes;
        _rootCluster = rootCluster; _fat = fat; _label = label;
    }

    public static FatVolume? TryOpen(IDiskReader disk, long partitionOffset, BootSectorInfo? boot = null)
    {
        try
        {
            if (partitionOffset < 0) return null;
            boot ??= FsDetector.Probe(disk, partitionOffset);
            if (boot == null || boot.Type is not (FsType.Fat12 or FsType.Fat16 or FsType.Fat32)) return null;
            return Create(disk, partitionOffset, boot);
        }
        catch (Exception e) when (!FatUtil.IsFatal(e)) { return null; }
    }

    static FatVolume? Create(IDiskReader disk, long partOffset, BootSectorInfo b)
    {
        long bps = b.BytesPerSector, spc = b.SectorsPerCluster;
        if (bps < 512 || bps > 4096 || !FatUtil.IsPow2(bps) || spc < 1 || spc > 128 || !FatUtil.IsPow2(spc)) return null;
        long cs = bps * spc;
        if (b.ReservedSectors < 1 || b.NumFats < 1 || b.NumFats > 4 || b.SectorsPerFat < 1 || b.TotalSectors < 1) return null;
        bool fat32 = b.Type == FsType.Fat32;
        if (fat32 ? b.RootCluster < 2 : b.RootEntryCount < 1) return null;
        long rootDirSectors = fat32 ? 0 : (b.RootEntryCount * 32L + bps - 1) / bps;
        long dataStartSectors = b.ReservedSectors + b.NumFats * b.SectorsPerFat + rootDirSectors;
        if (dataStartSectors >= b.TotalSectors) return null;
        long clusterCount = (b.TotalSectors - dataStartSectors) / spc;
        if (clusterCount < 1) return null;

        long fatBytes = b.SectorsPerFat * bps;
        int kind = b.Type == FsType.Fat12 ? 12 : b.Type == FsType.Fat16 ? 16 : 32;
        long entries = fatBytes * 8 / kind;
        clusterCount = Math.Min(clusterCount, entries - 2);
        if (clusterCount < 1) return null;

        long dataStart = dataStartSectors * bps;
        long avail = disk.Length - partOffset;
        if (avail <= dataStart + cs) return null;
        long maxClusters = (avail - dataStart) / cs;
        if (clusterCount > maxClusters)
        {
            if (maxClusters < clusterCount / 2) return null;   // geometry does not fit the device
            clusterCount = maxClusters;
        }
        if (fat32 && b.RootCluster >= clusterCount + 2) return null;

        long fat1 = partOffset + b.ReservedSectors * bps;
        long fat2 = b.NumFats >= 2 ? fat1 + fatBytes : -1;
        if (fat1 + fatBytes > disk.Length) return null;
        long length = Math.Min(b.TotalSectors * bps, avail);
        long rootAbs = partOffset + (b.ReservedSectors + b.NumFats * b.SectorsPerFat) * bps;
        long rootBytes = Math.Min(rootDirSectors * bps, FatUtil.MaxDirBytes);
        if (!fat32 && rootAbs + rootBytes > disk.Length) return null;
        var table = new FatTable(disk, fat1, fat2, fatBytes, kind, clusterCount + 2);
        return new FatVolume(disk, b.Type, partOffset, length, (int)cs, clusterCount, partOffset + dataStart,
            rootAbs, rootBytes, fat32 ? b.RootCluster : 0, table, string.IsNullOrWhiteSpace(b.Label) ? null : b.Label!.Trim());
    }

    // ------------------------------------------------------------------ enumeration

    public void Enumerate(IScanSink sink, long rootId, int volumeIndex, OperationControl ctl, OperationStatus status)
    {
        status.SetPhase($"Reading FAT directories (partition at {Fmt.Size(_partOffset)})", 0, "files");
        var st = new FatEnumState { Sink = sink, RootId = rootId, VolumeIndex = volumeIndex, Ctl = ctl, Status = status };
        var root = new FatDirJob { ParentId = rootId, First = _rootCluster, IsRoot = true, FixedRoot = _type != FsType.Fat32 };
        if (!root.FixedRoot) st.Visited.Add(_rootCluster);
        st.Queue.Enqueue(root);
        while (st.Queue.Count > 0)
        {
            ctl.Checkpoint();
            var job = st.Queue.Dequeue();
            try { ProcessJob(st, job); }
            catch (Exception e) when (!FatUtil.IsFatal(e))
            {
                Interlocked.Increment(ref status.Errors);
                status.AddLog($"FAT: directory at cluster {job.First} skipped: {e.Message}");
            }
        }
    }

    long ClusterAbs(long c) => _dataBaseAbs + (c - 2) * _cs;

    void ProcessJob(FatEnumState st, FatDirJob job)
    {
        List<DataRun>? runs;
        if (job.FixedRoot) runs = new List<DataRun> { new DataRun(_rootAbs, _rootBytes) };
        else if (!job.Deleted)
        {
            var rb = new FatRunBuilder(_dataBaseAbs, _cs);
            _fat.Follow(job.First, FatUtil.MaxDirBytes / _cs + 1, rb, out _);
            runs = rb.Runs;
        }
        else runs = DeletedDirRuns(job.First, job.PreferChain);
        if (runs == null || runs.Count == 0) return;
        var data = FatUtil.ReadRuns(_disk, runs, FatUtil.MaxDirBytes);
        ParseDir(st, job, data);
    }

    bool ReadCluster(long c, byte[] buf)
    {
        try { return _disk.Read(ClusterAbs(c), buf) == buf.Length; }
        catch (Exception e) when (!FatUtil.IsFatal(e)) { return false; }
    }

    bool IsDotEntry(ReadOnlySpan<byte> buf, long first)
    {
        if (buf.Length < 32 || buf[0] != (byte)'.' || (buf[11] & 0x10) == 0) return false;
        for (int i = 1; i < 11; i++) if (buf[i] != 0x20) return false;
        long c = BinaryPrimitives.ReadUInt16LittleEndian(buf[26..]);
        if (_type == FsType.Fat32) c |= (long)BinaryPrimitives.ReadUInt16LittleEndian(buf[20..]) << 16;
        return c == first;
    }

    static bool LooksLikeDirCluster(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < 32 || buf[0] == 0) return false;
        int valid = 0;
        for (int o = 0; o + 32 <= buf.Length; o += 32)
        {
            var e = buf.Slice(o, 32);
            if (e[0] == 0) break;
            if ((e[11] & 0x3F) == 0x0F) { if (e[26] != 0 || e[27] != 0) return false; valid++; continue; }
            if (!IsPlausibleShort(e)) return false;
            valid++;
        }
        return valid > 0;
    }

    static bool IsPlausibleShort(ReadOnlySpan<byte> e)
    {
        if ((e[11] & 0xC0) != 0) return false;
        if (e[0] < 0x20 && e[0] != 0x05) return false;
        for (int i = 1; i < 11; i++) if (e[i] < 0x20) return false;
        return true;
    }

    List<DataRun>? DeletedDirRuns(long first, bool preferChain)
    {
        if (first < 2 || first >= _limit) return null;
        var buf = new byte[_cs];
        if (preferChain)
        {
            var rb = new FatRunBuilder(_dataBaseAbs, _cs);
            _fat.Follow(first, FatUtil.MaxDirBytes / _cs + 1, rb, out _);
            if (rb.Clusters > 0 && ReadCluster(first, buf) && IsDotEntry(buf, first)) return rb.Runs;
        }
        if (!_fat.IsFree(first)) return null;
        if (!ReadCluster(first, buf) || !IsDotEntry(buf, first)) return null;
        var runs = new List<DataRun>();
        var run = new DataRun(ClusterAbs(first), _cs);
        int count = 1;
        long c = first;
        while (count < 256 && c + 1 < _limit)
        {
            c++;
            if (!_fat.IsFree(c) || !ReadCluster(c, buf) || !LooksLikeDirCluster(buf)) break;
            if (run.DeviceOffset + run.Length == ClusterAbs(c)) run = run with { Length = run.Length + _cs };
            else { runs.Add(run); run = new DataRun(ClusterAbs(c), _cs); }
            count++;
        }
        runs.Add(run);
        return runs;
    }

    // ------------------------------------------------------------------ directory parsing

    static byte LfnChecksum(ReadOnlySpan<byte> n11)
    {
        int s = 0;
        for (int i = 0; i < 11; i++) s = (((s & 1) << 7) + (s >> 1) + n11[i]) & 0xFF;
        return (byte)s;
    }

    static void StoreLfn(ReadOnlySpan<byte> e, char[] dst, int part)
    {
        int b = part * 13;
        for (int k = 0; k < 13; k++) dst[b + k] = (char)BinaryPrimitives.ReadUInt16LittleEndian(e[LfnOffsets[k]..]);
    }

    static string BuildName(ReadOnlySpan<char> chars)
    {
        var sb = new StringBuilder(chars.Length);
        foreach (char c in chars) { if (c == '\0' || c == '￿') break; sb.Append(c); }
        return sb.ToString();
    }

    void ParseDir(FatEnumState st, FatDirJob job, byte[] data)
    {
        int n = Math.Min(data.Length / 32, FatUtil.MaxDirEntries);
        var lfn = new char[20 * 13];
        int liveCount = 0, expect = 0; byte sum = 0;
        int delStart = -1, delCount = 0;
        for (int i = 0; i < n; i++)
        {
            var e = data.AsSpan(i * 32, 32);
            byte b0 = e[0];
            if (b0 == 0) break;
            st.Tick();
            if ((e[11] & 0x3F) == 0x0F)
            {
                if (b0 == 0xE5)
                {
                    if (delStart >= 0 && delStart + delCount == i) delCount++; else { delStart = i; delCount = 1; }
                    liveCount = 0; expect = 0;
                    continue;
                }
                delStart = -1; delCount = 0;
                if ((b0 & 0x40) != 0)
                {
                    int cnt = b0 & 0x3F;
                    if (cnt < 1 || cnt > 20) { liveCount = 0; expect = 0; }
                    else
                    {
                        liveCount = cnt; sum = e[13]; expect = cnt - 1;
                        Array.Fill(lfn, '￿', 0, cnt * 13);
                        StoreLfn(e, lfn, cnt - 1);
                    }
                }
                else if (liveCount > 0 && b0 == expect && expect >= 1 && e[13] == sum) { StoreLfn(e, lfn, b0 - 1); expect--; }
                else { liveCount = 0; expect = 0; }
                continue;
            }

            bool deleted = b0 == 0xE5;
            string? longName = null;
            if (!deleted)
            {
                if (liveCount > 0 && expect == 0 && LfnChecksum(e[..11]) == sum)
                {
                    string s = BuildName(lfn.AsSpan(0, liveCount * 13));
                    if (s.Length > 0) longName = s;
                }
            }
            else if (delCount > 0) longName = DeletedLongName(data, delStart, delCount, e);
            liveCount = 0; expect = 0; delStart = -1; delCount = 0;

            try { HandleShort(st, job, e, longName, deleted); }
            catch (Exception ex) when (!FatUtil.IsFatal(ex)) { Interlocked.Increment(ref st.Status.Errors); }
        }
    }

    static string? DeletedLongName(byte[] data, int start, int count, ReadOnlySpan<byte> shortEntry)
    {
        if (count > 20) { start += count - 20; count = 20; }
        var chars = new char[count * 13];
        // physical order is last part first: concatenate in reverse physical order
        for (int j = 0; j < count; j++)
        {
            var le = data.AsSpan((start + count - 1 - j) * 32, 32);
            StoreLfn(le, chars, j);
        }
        string name = BuildName(chars);
        if (!FatUtil.IsPlausibleName(name, false)) return null;
        byte chk = data[(start + count - 1) * 32 + 13];
        Span<byte> n11 = stackalloc byte[11];
        shortEntry[..11].CopyTo(n11);
        char up = char.ToUpperInvariant(name[0]);
        if (up < 0x100) { n11[0] = (byte)up; if (LfnChecksum(n11) == chk) return name; }
        for (int b = 0; b < 256; b++) { n11[0] = (byte)b; if (LfnChecksum(n11) == chk) return name; }
        return null;
    }

    static string ShortName(ReadOnlySpan<byte> e, bool deleted)
    {
        Span<byte> nm = stackalloc byte[11];
        e[..11].CopyTo(nm);
        if (deleted) nm[0] = (byte)'_';
        else if (nm[0] == 0x05) nm[0] = 0xE5;
        int bl = 8; while (bl > 0 && nm[bl - 1] == 0x20) bl--;
        int el = 3; while (el > 0 && nm[8 + el - 1] == 0x20) el--;
        string b = FatUtil.Latin1(nm[..bl]), x = FatUtil.Latin1(nm.Slice(8, el));
        byte nt = e[12];
        if ((nt & 0x08) != 0) b = b.ToLowerInvariant();
        if ((nt & 0x10) != 0) x = x.ToLowerInvariant();
        return el > 0 ? b + "." + x : b;
    }

    void HandleShort(FatEnumState st, FatDirJob job, ReadOnlySpan<byte> e, string? longName, bool deleted)
    {
        byte attr = e[11];
        if ((attr & 0x08) != 0)
        {
            if (job.IsRoot && !deleted && (attr & 0x10) == 0) { var l = FatUtil.Latin1(e[..11]).Trim(); if (l.Length > 0) _label = l; }
            return;
        }
        if (e[0] == (byte)'.')
        {
            bool dot = true;
            for (int i = 1; i < 11; i++) if (e[i] != 0x20 && !(i == 1 && e[1] == (byte)'.')) { dot = false; break; }
            if (dot) return;
        }
        if (!IsPlausibleShort(e)) return;

        bool isDir = (attr & 0x10) != 0;
        long cluster = BinaryPrimitives.ReadUInt16LittleEndian(e[26..]);
        if (_type == FsType.Fat32) cluster |= (long)BinaryPrimitives.ReadUInt16LittleEndian(e[20..]) << 16;
        long size = BinaryPrimitives.ReadUInt32LittleEndian(e[28..]);
        bool effDeleted = deleted || job.Deleted;
        string name = FatUtil.CleanName(longName ?? ShortName(e, deleted));
        if (name.Length == 0) return;

        var item = new RecoveredItem
        {
            Id = st.Sink.NewId(),
            ParentId = job.ParentId,
            Name = name,
            IsDirectory = isDir,
            IsDeleted = effDeleted,
            Size = isDir ? 0 : size,
            CreatedUtcTicks = TimeUtil.FromDos(BinaryPrimitives.ReadUInt16LittleEndian(e[16..]), BinaryPrimitives.ReadUInt16LittleEndian(e[14..]), e[13]),
            ModifiedUtcTicks = TimeUtil.FromDos(BinaryPrimitives.ReadUInt16LittleEndian(e[24..]), BinaryPrimitives.ReadUInt16LittleEndian(e[22..])),
            Source = FileSource.Fat,
            VolumeIndex = st.VolumeIndex,
        };
        if (isDir)
        {
            item.Quality = Recoverability.Good;
            st.Sink.Add(item);
            if (job.Depth < FatUtil.MaxDepth && cluster >= 2 && cluster < _limit && st.Visited.Add(cluster))
                st.Queue.Enqueue(new FatDirJob { ParentId = item.Id, First = cluster, Deleted = effDeleted, Depth = job.Depth + 1, PreferChain = effDeleted && !deleted });
            return;
        }
        FileData(cluster, size, effDeleted, effDeleted && !deleted, out var runs, out var q);
        item.Runs = runs; item.Quality = q;
        st.Sink.Add(item);
    }

    void FileData(long first, long size, bool effDeleted, bool liveInDeleted, out DataRun[] runs, out Recoverability q)
    {
        runs = Array.Empty<DataRun>();
        if (size == 0) { q = Recoverability.Good; return; }
        if (first < 2 || first >= _limit) { q = Recoverability.NoData; return; }
        long need = (size + _cs - 1) / _cs;
        if (!effDeleted || liveInDeleted)
        {
            var rb = new FatRunBuilder(_dataBaseAbs, _cs);
            _fat.Follow(first, need, rb, out _);
            if (rb.Clusters >= need) { runs = rb.Runs.ToArray(); q = Recoverability.Good; return; }
            if (!effDeleted) { runs = rb.Runs.ToArray(); q = rb.Clusters == 0 ? Recoverability.NoData : Recoverability.Poor; return; }
        }
        runs = FatUtil.Contiguous(first, need, _limit, _dataBaseAbs, _cs, out bool clamped);
        q = FatUtil.UsageQuality(runs, _dataBaseAbs, _cs, _fat.IsFree);
        if (q == Recoverability.Good && clamped) q = Recoverability.Poor;
    }
}
